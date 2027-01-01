using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    internal Action? BeforeIndexRegistrationInsert { get; set; }
    internal Action<ulong>? IndexBuildStarted { get; set; }
    internal Action<ulong, bool>? IndexBuildStopped { get; set; }
    internal Action<ulong, int>? IndexPagesReclaimed { get; set; }

    private static readonly string _errorGraphStoreDropIndexAsyncFailure2 = ErrorMessages.GraphStoreDropIndexAsyncFailure2;

    private const ulong adjacencyId = GraphLockNamespaces.Adjacency;
    private const string treeName = "graph";
    // A build holds eight full leaves, the leaf it fills and one node per level.
    private const long treeBuildBytes = 12 * 8 * 1024;
    private static readonly Guid _maximumTypeId = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private readonly Dictionary<ulong, (PageId Page, int Slot, long Root)> _registrations = new();
    // Lock order: coordinator apply gate -> registry -> directory _sync. Failure rebuilds
    // take only the registry lock and never wait for apply admission while holding it.
    private readonly object _indexRegistrySync = new();
    private BTreeIndexManager _indexes = null!;

    // Set while the trees in memory are not those of the storage. The next use reads them again.
    private volatile bool _indexesUnread;
    private readonly Action _forgetIndexes;

    private BTreeIndexManager Indexes
    {
        get
        {
            RefreshIndexes();
            return _indexes;
        }
    }

    /// <summary>
    /// Gets the index leaves that wait for the index-maintenance worker.
    /// </summary>
    internal BTreePruneQueue IndexPruning { get; }

    internal Action? AfterIndexRegistrationsCleared { get; set; }
    internal Action? BeforeIndexReclamation { get; set; }
    internal Action? AfterIndexPrune { get; set; }
    internal Action<int>? AfterPostingCountRefresh { get; set; }

    // Only backfills reserve exact-key workspace, through their high-water mark.
    internal static IndexKey BuildExactKey(object? value, ulong node, Action<long> reserve)
    {
        long length = GraphRecordCodec.KeyLength(value);
        // Non-text scalars need the 32-byte writer, its aligned 64-byte
        // buffer, and aligned prefix/suffix arrays. Strings also grow the
        // writer and allocate their UTF-16 bytes before the prefix is copied.
        long workspace = value is string ? 256L + 8L * length : 176L + 2L * ((length + 7L) & ~7L);
        reserve(workspace);
        return Composite(GraphRecordCodec.Key(value), node);
    }

    public bool HasIndex(string label, string propertyKey, TransactionSnapshot snapshot)
    {
        // Checked here, not only per definition: a store without index definitions never reads one.
        ArgumentNullException.ThrowIfNull(snapshot);
        return Definition(label, propertyKey, snapshot) is not null;
    }

    // The definition's label and property name must fit one record.
    internal async ValueTask CreateIndexAsync(string label, string propertyKey, TransactionContext context,
        Action<int>? visit, Action<long>? reserve, CancellationToken cancellationToken, bool text = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyKey);
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        var latest = Latest(context);
        if (Definition(label, propertyKey, latest, text) is not null) { throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphStoreCreateIndexAsyncFailure, label, propertyKey)); }
        ulong id = ReserveIndexId();
        var record = new GraphRecord(3, id, Label: label, PropertyKey: propertyKey, Revision: text ? 1UL : 0UL);
        byte[] bytes = await EncodeAsync(record, context.Sequence).ConfigureAwait(false);
        IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries = text
            ? CollectTextEntries(label, propertyKey, latest, visit, reserve, cancellationToken)
            : CollectExactEntries(label, propertyKey, latest, visit, reserve, cancellationToken);
        await BuildTreeAsync(record, bytes, entries, context, reserve, cancellationToken).ConfigureAwait(false);
    }

    private IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> CollectTextEntries(string label,
        string propertyKey, TransactionSnapshot snapshot, Action<int>? visit, Action<long>? reserve, CancellationToken cancellationToken)
    {
        var entries = new GraphTextIndexEntries(reserve);
        foreach (ulong node in StreamLabelIds([label], snapshot, cancellationToken, visit is null ? null : () => visit(1), reserve))
        {
            var (reference, found) = Find(1, node, snapshot, property: propertyKey)!.Value;
            if (!found.Node!.Value.Properties.TryGetValue(propertyKey, out var value) || value is not string text) { continue; }
            visit?.Invoke(1);
            entries.Add(text, node, reference.Location, reference.Writer, cancellationToken);
        }
        return entries.Read();
    }

    private List<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> CollectExactEntries(string label,
        string propertyKey, TransactionSnapshot snapshot, Action<int>? visit, Action<long>? reserve, CancellationToken cancellationToken)
    {
        reserve?.Invoke(32);
        var entries = new List<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)>();
        long keyWorkspace = 0;
        void ReserveKeyWorkspace(long required)
        {
            if (required <= keyWorkspace) { return; }
            reserve?.Invoke(required - keyWorkspace);
            keyWorkspace = required;
        }
        foreach (ulong node in StreamLabelIds([label], snapshot, cancellationToken, visit is null ? null : () => visit(1), reserve))
        {
            var (reference, found) = Find(1, node, snapshot, property: propertyKey)!.Value;
            if (!found.Node!.Value.Properties.TryGetValue(propertyKey, out var value)) { continue; }
            AddEntry(entries, BuildExactKey(value, node, ReserveKeyWorkspace), reference, reserve);
        }
        // Preserve exact-key validation in label-scan order, then admit buffered insertions
        // before the first page allocation.
        foreach (var entry in entries) { cancellationToken.ThrowIfCancellationRequested(); visit?.Invoke(1); }
        SortEntries(entries);
        return entries;
    }

    private static void AddEntry(List<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries, IndexKey key,
        Reference reference, Action<long>? reserve)
    {
        if (entries.Count == entries.Capacity)
        {
            int capacity = entries.Capacity == 0 ? 4 : checked(entries.Capacity * 2);
            // Include owned entry slots and array headers before growing the backfill buffer.
            reserve?.Invoke(24 + 32L * (capacity - entries.Capacity));
            entries.Capacity = capacity;
        }
        reserve?.Invoke(32L + key.Length);
        entries.Add((key, reference.Location, reference.Writer));
    }

    // Every key ends in its node or relationship id, so no two of them are equal.
    private static void SortEntries(List<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries)
        => entries.Sort(static (left, right) => left.Key.CompareTo(right.Key));

    // The entries come in key order.
    private async ValueTask BuildTreeAsync(GraphRecord record, byte[] bytes,
        IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries,
        TransactionContext context, Action<long>? reserve, CancellationToken cancellationToken)
    {
        ulong id = record.Id;
        reserve?.Invoke(treeBuildBytes);
        bool buildSucceeded = false;
        try
        {
            IndexBuildStarted?.Invoke(id);
            // The creator pins this later owner, while this short fence advances the
            // manager's idle horizon so abandoned chunks retire without a new user write.
            await AdvanceIndexOwnerHorizonAsync(cancellationToken).ConfigureAwait(false);
            ScheduleIndexReclamation(id);
            var index = await ApplyIndexBuildAsync(context, async bracket =>
            {
                var created = await Indexes.CreateIndexAsync(context, id, new IndexDefinition(treeName), cancellationToken).ConfigureAwait(false);
                SaveRegistrations(bracket);
                return created;
            }, cancellationToken).ConfigureAwait(false);
            AfterTextIndexMutation?.Invoke("build-root");

            var admission = TransactionCheckpointInterlock.ForStorage(_storage);
            using var build = index.BulkBuild(entries.Select(static e =>
                new BTreeBuildEntry(e.Key, e.EntryReference, new BTreeEntryVersion(e.Writer, 0))),
                cancellationToken).GetEnumerator();
            while (true)
            {
                AfterTextIndexMutation?.Invoke("build-chunk-start");
                using (admission.Enter("IndexBuild", (long)id, cancellationToken))
                {
                    AfterTextIndexMutation?.Invoke("build-chunk-admitted");
                    if (!build.MoveNext()) { break; }
                }
                AfterTextIndexMutation?.Invoke("build-chunk");
            }
            AfterTextIndexMutation?.Invoke("build-installed");

            bool published = false;
            ulong inserted = await ApplyAsync(context, bracket =>
            {
                var location = Insert(bracket, bytes, context);
                published = PublishMarked(record, location, context.Sequence);
                if (record.Revision == 4) { AfterTextIndexMutation?.Invoke("publish-definition"); }
                return new ValueTask<ulong>(location);
            }, cancellationToken).ConfigureAwait(false);
            if (!published) { Add(record, inserted, context.Sequence); }
            AfterTextIndexMutation?.Invoke("build-published");
            buildSucceeded = true;
        }
        finally { IndexBuildStopped?.Invoke(id, buildSucceeded); }
    }

    private async ValueTask AdvanceIndexOwnerHorizonAsync(CancellationToken cancellationToken)
    {
        var fence = await _coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
        await _coordinator.RollbackAsync(fence, CancellationToken.None).ConfigureAwait(false);
    }

    // A concurrent change since the snapshot aborts the drop. Older snapshots
    // retain the tree after its definition is dropped.
    internal async ValueTask DropIndexAsync(string label, string propertyKey, TransactionContext context, CancellationToken cancellationToken, bool text)
    {
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        var definition = Definition(label, propertyKey, context.Snapshot, text)
            ?? throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphStoreDropIndexAsyncFailure, label, propertyKey));
        if (Definition(label, propertyKey, Latest(context), text)?.Id != definition.Id)
        {
            throw new TransactionAbortedException(_errorGraphStoreDropIndexAsyncFailure2);
        }
        var found = Find(3, definition.Id, context.Snapshot)!.Value;
        await ApplyAsync(context, bracket =>
        {
            Tombstone(bracket, found.Reference, context);
            return new ValueTask<bool>(true);
        }, cancellationToken).ConfigureAwait(false);
        ScheduleIndexReclamation(definition.Id);
    }

    // Entries of one key are candidates: long strings with one beginning and numbers with one
    // Float64 value share it. The stored value decides.
    internal async IAsyncEnumerable<StoredGraphNode> StreamIndexAsync(string label, string propertyKey, object? value,
        TransactionSnapshot snapshot, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        Action? visit = null, Action<long>? reserve = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var definition = Definition(label, propertyKey, snapshot)
            ?? throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphStoreDropIndexAsyncFailure, label, propertyKey));
        var key = GraphRecordCodec.Key(value);
        reserve?.Invoke(OpeningBytes(key.Length + sizeof(ulong)));
        byte results = 0;
        await using var cursor = ResolveIndex(definition.Id).OpenCursor(snapshot,
            new IndexKeyRange(Composite(key, 0), Composite(key, ulong.MaxValue), true, true), cancellationToken: cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            ReserveScan(reserve, ref results, key.Length + sizeof(ulong));
            visit?.Invoke();
            if (ReadAt(cursor.CurrentEntryReference, snapshot)?.Record.Node is { } node
                && node.Labels.Contains(label, StringComparer.Ordinal) && node.Properties.TryGetValue(propertyKey, out var actual)
                && GraphRecordCodec.ScalarEquals(actual, value) && cursor.CurrentKey.Equals(Composite(key, node.Id)))
            { yield return node; }
        }
    }

    /// <summary>
    /// Scrubs unproven index writers after coordinator record recovery and before checkpoint.
    /// </summary>
    public async ValueTask RecoverIndexesAsync(IReadOnlySet<TransactionSequence> writers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writers);
        using var bracket = _storage.BeginTransaction();
        await Indexes.PurgeWritersAsync(bracket, writers, cancellationToken).ConfigureAwait(false);
        SaveRegistrations(bracket);
        bracket.Commit();
        // An unproven writer can have hidden the only posting of a name until now.
        if (writers.Count != 0) { LoadTokens(); }
    }

    private GraphRecord[] MutationDefinitions(TransactionContext context)
    {
        var latest = Definitions(Latest(context));
        if (context.IsolationLevel != IsolationLevel.Snapshot || _definitions.Count == latest.Length) { return latest; }
        // A Snapshot writer can still plan against a tree dropped after its snapshot.
        // Maintain that pinned tree as well as current trees so it sees its own new versions.
        List<GraphRecord>? union = null;
        foreach (var prior in Definitions(context.Snapshot))
        {
            bool present = false;
            foreach (var current in latest) { if (current.Id == prior.Id) { present = true; break; } }
            if (present) { continue; }
            (union ??= new List<GraphRecord>(latest)).Add(prior);
        }
        return union?.ToArray() ?? latest;
    }

    private GraphRecord[] Definitions(TransactionSnapshot snapshot)
    {
        var definitions = new List<GraphRecord>();
        foreach (ulong id in DefinitionIds())
        {
            OnIndexDefinitionRead?.Invoke();
            if (Find(3, id, snapshot) is { } found && found.Record.Revision < 2) { definitions.Add(found.Record); }
        }
        return definitions.ToArray();
    }

    private GraphRecord? Definition(string label, string propertyKey, TransactionSnapshot snapshot, bool text = false)
    {
        foreach (var definition in Definitions(snapshot))
        {
            if (definition.Label == label && definition.PropertyKey == propertyKey && (definition.Revision == 1) == text) { return definition; }
        }
        return null;
    }

    private BTreeIndex ResolveIndex(ulong id) => Indexes.TryGetIndex(id, treeName, out var index)
        ? index : throw new StorageCorruptionException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphStoreResolveIndexFailure, id));

    private static IndexKey AdjacencyKey(ulong nodeId, GraphIncidentDirection direction, Guid typeId, ulong relationshipId)
    {
        var bytes = new byte[33];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, nodeId);
        bytes[8] = (byte)direction;
        typeId.TryWriteBytes(bytes.AsSpan(9, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(25), relationshipId);
        return new IndexKey(bytes);
    }

    private async ValueTask InsertAdjacencyAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
    {
        var edge = record.Relationship!.Value;
        await InsertIndexAsync(adjacencyId, AdjacencyKey(edge.SourceId, GraphIncidentDirection.Outgoing, record.TypeId, edge.Id), location, context, token).ConfigureAwait(false);
        await InsertIndexAsync(adjacencyId, AdjacencyKey(edge.TargetId, GraphIncidentDirection.Incoming, record.TypeId, edge.Id), location, context, token).ConfigureAwait(false);
    }

    private static IndexKey Composite(IndexKey prefix, ulong id)
    {
        var bytes = new byte[prefix.Length + 8];
        prefix.Encoded.Span.CopyTo(bytes);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(prefix.Length), id);
        return new IndexKey(bytes);
    }

    private async ValueTask InsertIndexAsync(ulong id, IndexKey key, ulong location, TransactionContext context, CancellationToken cancellationToken)
    {
        await ResolveIndex(id).InsertAsync(context, key, location, cancellationToken).ConfigureAwait(false);
        _coordinator.VersionStore.RecordIndexEntryCreated(context.Sequence, new IndexUndo(this, id), key.Encoded, location);
    }

    private async ValueTask DeleteIndexEntryAsync(ulong id, IndexKey key, ulong location, TransactionContext context, CancellationToken cancellationToken)
    {
        await ResolveIndex(id).DeleteAsync(context, key, location, cancellationToken).ConfigureAwait(false);
        _coordinator.VersionStore.RecordIndexEntryTombstoned(context.Sequence, new IndexUndo(this, id), key.Encoded, location);
    }

    internal async ValueTask<long> PruneIndexesAsync(TransactionSequence bound, CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? failure = null;
        long pruned = 0;
        Retirement.StartRound();
        try { ReclaimRetiredIndexes(bound, cancellationToken); }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure = ExceptionDispatchInfo.Capture(error); }
        try
        {
            pruned = await Indexes.PruneAsync(bound, cancellationToken).ConfigureAwait(false);
            AfterIndexPrune?.Invoke();
        }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure ??= ExceptionDispatchInfo.Capture(error); }
        try
        {
            int refreshed = RefreshPostingCounts(cancellationToken);
            AfterPostingCountRefresh?.Invoke(refreshed);
        }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure ??= ExceptionDispatchInfo.Capture(error); }
        failure?.Throw();
        return pruned;
    }

    private void OpenIndexes() => OpenIndexes(scheduleReclamation: true);

    private void OpenIndexes(bool scheduleReclamation)
    {
        lock (_indexRegistrySync)
        {
            // Nobody may use a part of the set, not during the read and not after it failed.
            _indexesUnread = true;
            ReadIndexes(scheduleReclamation);
            _indexesUnread = false;
        }
    }

    // Runs under the apply gate, so no other writer sees the trees before they are read again. A
    // failed statement can have made trees whose pages its rollback freed, and a build publishes a
    // tree that the set does not have. A read of the set by another thread ends first.
    private void ForgetIndexes()
    {
        lock (_indexRegistrySync) { _indexesUnread = true; }
    }

    private void RefreshIndexes()
    {
        if (!_indexesUnread) { return; }
        lock (_indexRegistrySync)
        {
            if (_indexesUnread) { OpenIndexes(); }
        }
    }

    // The caller holds the registry lock.
    private void ReadIndexes(bool scheduleReclamation)
    {
        _registrations.Clear();
        AfterIndexRegistrationsCleared?.Invoke();
        var registrations = new List<BTreeIndexRegistration>();
        var postings = new List<PostingIndexRegistration>();
        List<HnswIndexRegistration>? vectors = null;
        foreach (var (registration, page, slot) in ReadRegistrations(_storage))
        {
            // Open runs after logical scrub. Recheck recovered liveness before attaching
            // trees or collecting abandoned owners; a refusal cannot reclaim other data.
            if (registration.RootPageId < 0 && RetirementStatus(registration.ObjectId, _coordinator.PruneBound, receipt: true) == 0)
            { throw new StorageCorruptionException(page, slot, ErrorMessages.RegistrationIdentityInvalid); }
            if (registration.RootPageId > 0)
            {
                if (registration.Definition.Kind == IndexKind.Posting)
                { postings.Add(PostingRegistration(registration)); }
                else if (registration.Definition.Kind == IndexKind.Hnsw)
                { (vectors ??= []).Add(VectorRegistration(registration)); }
                else { registrations.Add(registration); }
            }
            _registrations.Add(registration.ObjectId, (page, slot, registration.RootPageId));
            if (scheduleReclamation) { ScheduleIndexReclamation(registration.ObjectId); }
        }
        _indexes = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = _storage,
            TransactionSource = ResolveStatementBracket,
            PruneBound = () => _coordinator.PruneBound,
            PruneQueue = IndexPruning,
            ExistingIndexes = registrations
        });
        _postings = PostingIndexManager.Create(_indexes, postings);
        _vectors = vectors is null ? null : HnswIndexManager.Create(_indexes, vectors);
        _hasSearchIndexes = postings.Count != 0 || vectors is not null;
        _hasDirectory = _registrations.ContainsKey(nodesId);
        lock (_sync)
        {
            // Include dropped generations until their last reader releases the tree.
            bool points = false;
            foreach (var (id, reference) in _definitions)
            {
                if (reference.Revision == 4 && _registrations.TryGetValue(id, out var entry) && entry.Root > 0)
                { points = true; break; }
            }
            _hasPointIndexes = points;
        }
    }

    private static List<(BTreeIndexRegistration Registration, PageId Page, int Slot)> ReadRegistrations(GraphStorage storage)
    {
        var registrations = new List<(BTreeIndexRegistration, PageId, int)>();
        var ids = new HashSet<ulong>();
        using var iterator = storage.GetUnitIterator(1);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            if (unit.Data.Length != 34) { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationLengthInvalid); }
            using var stream = new MemoryStream(unit.Data.ToArray(), false);
            using var reader = new BinaryReader(stream);
            ulong writer = reader.ReadUInt64(), deleter = reader.ReadUInt64();
            byte kind = reader.ReadByte();
            if (writer != 0 || deleter != 0 || kind is not (4 or 5 or 6))
            {
                throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationHeaderInvalid);
            }
            if (reader.ReadByte() != GraphRecordCodec.FormatVersion) { throw GraphRecordCodec.UnsupportedFormat(unit.PageId, unit.SlotIndex); }
            ulong id = reader.ReadUInt64();
            long root = reader.ReadInt64();
            if (id == 0 || root == 0 || root == long.MinValue || !ids.Add(id) ||
                root < 0 && IsReserved(id)) { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationIdentityInvalid); }
            if (root > 0)
            {
                using var page = storage.PageManager.GetPage((PageId)root);
                if (page.Page.OwnerId != id) { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationIdentityInvalid); }
            }
            registrations.Add((new BTreeIndexRegistration(id, new IndexDefinition(treeName, kind switch
            { 6 => IndexKind.Hnsw, 5 => IndexKind.Posting, _ => IndexKind.BTree }), root), unit.PageId, unit.SlotIndex));
        }
        // The first element creates every fixed tree in one bracket, so a missing one is a lost registration.
        if (_fixedTrees.Count(ids.Contains) is not 0 and int found && found != _fixedTrees.Length)
        { throw new StorageCorruptionException(ErrorMessages.DirectoryMissing); }
        return registrations;
    }

    private void SaveRegistrations(StorageTransaction bracket)
    {
        foreach (var registration in Indexes.ExportRegistrations())
        {
            if (_registrations.TryGetValue(registration.ObjectId, out var prior) && prior.Root == registration.RootPageId) { continue; }
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            writer.Write(0UL); writer.Write(0UL); writer.Write((byte)4); writer.Write(GraphRecordCodec.FormatVersion);
            writer.Write(registration.ObjectId); writer.Write(registration.RootPageId);
            if (_registrations.ContainsKey(registration.ObjectId))
            {
                _storage.UpdateEntry(bracket, prior.Page, prior.Slot, stream.ToArray());
                _registrations[registration.ObjectId] = (prior.Page, prior.Slot, registration.RootPageId);
            }
            else
            {
                BeforeIndexRegistrationInsert?.Invoke();
                var location = _storage.InsertOwned(bracket, 1, stream.ToArray());
                _registrations[registration.ObjectId] = (location.PageId, location.SlotIndex, registration.RootPageId);
            }
        }
    }

    // The index manager's storage transaction for a context: the shared statement bracket the
    // coordinator owns, or this store's own error when there is none.
    private StorageTransaction ResolveStatementBracket(TransactionContext context) => _coordinator.TryGetStorageTransaction(context, out var bracket)
        ? bracket : throw new InvalidOperationException(ErrorMessages.StoreResolveStatementBracketFailure);

    [global::System.Diagnostics.DebuggerDisplay("IndexUndo")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphStore.IndexUndo.DebugView))]
    private sealed class IndexUndo : RecordVersionIndex
    {
        private readonly GraphStore _store;
        private readonly ulong _id;

        /// <summary>
        /// Initializes a new instance of the <see cref="IndexUndo"/> class.
        /// </summary>
        /// <param name="store">The graph store whose index registry resolves the index.</param>
        /// <param name="id">The identity of the index the undo entries target.</param>
        public IndexUndo(GraphStore store, ulong id)
        {
            _store = store;
            _id = id;
        }

        public override bool Equals(object? obj) => obj is IndexUndo other && ReferenceEquals(_store, other._store) && _id == other._id;
        public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_store), _id);

        protected override async ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
            TransactionSequence writer, CancellationToken cancellationToken)
        {
            if (_store.Indexes.TryGetIndex(_id, treeName, out var index))
            {
                await index.EraseAsync(transaction, new IndexKey(key), entryReference, new(writer, 0), cancellationToken).ConfigureAwait(false);
            }
            _store.GetPostingCounts(_id)?.Undo(key.Span, -1);
        }

        protected override async ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
            TransactionSequence writer, CancellationToken cancellationToken)
        {
            if (_store.Indexes.TryGetIndex(_id, treeName, out var index))
            {
                await index.ClearDeleterAsync(transaction, new IndexKey(key), entryReference, writer, cancellationToken).ConfigureAwait(false);
            }
            _store.GetPostingCounts(_id)?.Undo(key.Span, 1);
        }

        protected override void OnStatementRolledBackCore() => _store.GetPostingCounts(_id)?.MarkAll();

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphStore.IndexUndo value)
            {
                _ = value;
            }
        }
    }
}
