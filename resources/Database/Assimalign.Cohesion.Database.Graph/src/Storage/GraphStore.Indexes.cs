using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage;

public sealed partial class GraphStore
{
    internal Action? BeforeIndexRegistrationInsert { get; set; }
    internal Action<ulong>? IndexBuildStarted { get; set; }
    internal Action<ulong, bool>? IndexBuildStopped { get; set; }
    internal Action<ulong, int>? IndexPagesReclaimed { get; set; }

    private static readonly string _errorGraphStoreDropIndexAsyncFailure2 = ErrorMessages.GraphStoreDropIndexAsyncFailure2;

    private const ulong adjacencyId = GraphLockNamespaces.Adjacency;
    private const string treeName = "graph";
    private static readonly Guid _maximumTypeId = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private readonly Dictionary<ulong, (PageId Page, int Slot, long Root)> _registrations = new();
    // Lock order: coordinator apply gate -> registry -> directory _sync. Failure rebuilds
    // take only the registry lock and never wait for apply admission while holding it.
    private readonly object _indexRegistrySync = new();
    private BTreeIndexManager _indexes = null!;
    internal Action? AfterIndexRegistrationsCleared { get; set; }
    internal Action? BeforeIndexReclamation { get; set; }
    internal Action? AfterIndexPrune { get; set; }
    internal Action? AfterRelationshipTypeCountRefresh { get; set; }

    // Only backfills reserve exact-key workspace, through their high-water mark.
    private static IEnumerable<IndexKey> BuildExactKeys(object? value, ulong node, Action<long> reserve)
    {
        long length = GraphRecordCodec.KeyLength(value);
        if (length > GraphRecordCodec.MaximumKeyPrefix)
        { throw new GraphElementTooLargeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphRecordCodecKeyFailure, length, GraphRecordCodec.MaximumKeyPrefix)); }
        // Non-text scalars need the 32-byte writer, its aligned 64-byte
        // buffer, and aligned prefix/suffix arrays. Strings also grow the
        // writer and allocate their UTF-16 bytes before the prefix is copied.
        long workspace = value is string ? 256L + 8L * length : 176L + 2L * ((length + 7L) & ~7L);
        reserve(workspace);
        yield return Composite(GraphRecordCodec.Key(value), node);
    }

    /// <summary>Tests whether an exact property index is visible.</summary>
    /// <param name="label">Node label.</param><param name="propertyKey">Property name.</param><param name="snapshot">Visibility snapshot.</param><returns>True when an index is visible.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    public bool HasIndex(string label, string propertyKey, TransactionSnapshot snapshot)
    {
        // Checked here, not only per definition: a store without index definitions never reads one.
        ArgumentNullException.ThrowIfNull(snapshot);
        return Definition(label, propertyKey, snapshot) is not null;
    }

    /// <summary>
    /// Lists every exact or text property index visible to a snapshot in one pass over the index
    /// definitions, so a planner can match many labels and property keys without a lookup per pair.
    /// </summary>
    /// <param name="snapshot">Visibility snapshot.</param><returns>The visible indexes, each label/property/kind once.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    public IReadOnlyList<StoredGraphIndex> GetIndexes(TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var definitions = Definitions(snapshot);
        var indexes = new StoredGraphIndex[definitions.Length];
        for (int i = 0; i < definitions.Length; i++) { indexes[i] = new StoredGraphIndex(definitions[i].Label!, definitions[i].PropertyKey!, definitions[i].Revision == 1); }
        return indexes;
    }

    /// <summary>Builds a transactional B+Tree for a node label and property.</summary>
    /// <param name="label">Node label.</param><param name="propertyKey">Property name.</param><param name="context">Owning transaction.</param><param name="cancellationToken">Cancellation token.</param><returns>A task representing index creation.</returns>
    /// <exception cref="InvalidOperationException">An index already exists for this label/property pair, or <paramref name="context"/> is not active.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="ArgumentException">The label or property name is null or whitespace.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended while waiting for its writer lock.</exception>
    /// <exception cref="GraphElementTooLargeException">The names exceed one graph record, or an existing node's value exceeds the index key.</exception>
    public ValueTask CreateIndexAsync(string label, string propertyKey, TransactionContext context, CancellationToken cancellationToken = default)
        => CreateIndexAsync(label, propertyKey, context, null, null, cancellationToken, false);

    internal async ValueTask CreateIndexAsync(string label, string propertyKey, TransactionContext context,
        Action<int>? visit, Action<long>? reserve, CancellationToken cancellationToken, bool text = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyKey);
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        var latest = Latest(context);
        if (Definition(label, propertyKey, latest, text) is not null) { throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphStoreCreateIndexAsyncFailure, label, propertyKey)); }
        ulong id;
        do { id = (ulong)_storage.ReserveTransactionSequence(); } while (id <= 2); // Owners 0/1/2 hold catalog, registrations and entities.
        var record = new GraphRecord(3, id, Label: label, PropertyKey: propertyKey, Revision: text ? 1UL : 0UL);
        byte[] bytes = await EncodeAsync(record, context.Sequence).ConfigureAwait(false);
        reserve?.Invoke(32);
        var entries = new List<(Reference Reference, IndexKey Key)>();
        long keyWorkspace = 0;
        void ReserveKeyWorkspace(long required)
        {
            if (required <= keyWorkspace) { return; }
            reserve?.Invoke(required - keyWorkspace);
            keyWorkspace = required;
        }
        foreach (var node in StreamLabels([label], latest, cancellationToken, visit is null ? null : () => visit(1), reserve))
        {
            if (!node.Properties.TryGetValue(propertyKey, out var value)) { continue; }
            var reference = Find(1, node.Id, latest)!.Value.Reference;
            foreach (var key in text ? PropertyKeys(record, value, node.Id, cancellationToken, reserve, visit)
                : BuildExactKeys(value, node.Id, ReserveKeyWorkspace))
            {
                if (entries.Count == entries.Capacity)
                {
                    int capacity = entries.Capacity == 0 ? 4 : checked(entries.Capacity * 2);
                    // Include owned entry slots and array headers before growing the backfill buffer.
                    reserve?.Invoke(24 + 48L * (capacity - entries.Capacity));
                    entries.Capacity = capacity;
                }
                reserve?.Invoke(32L + key.Length);
                if (text) { visit?.Invoke(1); } // Text extraction and insertion share admission.
                entries.Add((reference, key));
            }
        }
        // Preserve exact-key validation in label-scan order, then admit buffered insertions
        // before the first page allocation. Oversized keys retain their original error order.
        if (!text) { foreach (var entry in entries) { cancellationToken.ThrowIfCancellationRequested(); visit?.Invoke(1); } }
        await BuildTreeAsync(record, bytes, entries, context, reserve, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask BuildTreeAsync(GraphRecord record, byte[] bytes, List<(Reference Reference, IndexKey Key)> entries,
        TransactionContext context, Action<long>? reserve, CancellationToken cancellationToken)
    {
        ulong id = record.Id;
        reserve?.Invoke(80L + IndexBuildLoop.ChunkSize * 96L);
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
                var created = await _indexes.CreateIndexAsync(context, id, new IndexDefinition(treeName), cancellationToken).ConfigureAwait(false);
                SaveRegistrations(bracket);
                return created;
            }, cancellationToken).ConfigureAwait(false);
            AfterTextIndexMutation?.Invoke("build-root");
            bool published = false;
            await IndexBuildLoop.RunAsync(entries, async (chunk, token) =>
            {
                AfterTextIndexMutation?.Invoke("build-chunk-start");
                await ApplyIndexBuildAsync(context, async bracket =>
                {
                    foreach (var entry in chunk)
                    {
                        await index.InsertVersionAsync(bracket, entry.Key, entry.Reference.Location,
                            entry.Reference.Writer, TransactionSequence.None, token).ConfigureAwait(false);
                        AfterTextIndexMutation?.Invoke("build-entry");
                    }
                    return true;
                }, token).ConfigureAwait(false);
                AfterTextIndexMutation?.Invoke("build-chunk");
            }, async token =>
            {
                ulong inserted = await ApplyAsync(context, bracket =>
                {
                    var location = Insert(bracket, bytes, context);
                    published = PublishMarked(record, location, context.Sequence);
                    if (record.Revision == 4) { AfterTextIndexMutation?.Invoke("publish-definition"); }
                    return new ValueTask<ulong>(location);
                }, token).ConfigureAwait(false);
                if (!published) { Add(record, inserted, context.Sequence); }
                AfterTextIndexMutation?.Invoke("build-published");
            }, cancellationToken).ConfigureAwait(false);
            buildSucceeded = true;
        }
        finally { IndexBuildStopped?.Invoke(id, buildSucceeded); }
    }

    private async ValueTask AdvanceIndexOwnerHorizonAsync(CancellationToken cancellationToken)
    {
        var fence = await _coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
        await _coordinator.RollbackAsync(fence, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Drops a node-property index definition; older snapshots retain its tree.</summary>
    /// <param name="label">Node label.</param><param name="propertyKey">Property name.</param><param name="context">Owning transaction.</param><param name="cancellationToken">Cancellation token.</param><returns>A task representing index deletion.</returns>
    /// <exception cref="InvalidOperationException">No visible index exists for this label/property pair, or <paramref name="context"/> is not active.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="TransactionAbortedException">The index changed after the transaction snapshot, or the transaction ended while waiting for its writer lock.</exception>
    public async ValueTask DropIndexAsync(string label, string propertyKey, TransactionContext context, CancellationToken cancellationToken = default)
        => await DropIndexAsync(label, propertyKey, context, cancellationToken, false).ConfigureAwait(false);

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

    /// <summary>Seeks an exact scalar property value through its B+Tree.</summary>
    /// <param name="label">Node label.</param><param name="propertyKey">Property name.</param><param name="value">Scalar value.</param><param name="snapshot">Visibility snapshot.</param><param name="cancellationToken">Cancellation token.</param><returns>The matching visible nodes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="InvalidOperationException">No visible index exists for this label/property pair.</exception>
    /// <exception cref="ArgumentException">The scalar bound is not a supported scalar.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <remarks>A value too long for the index key matches nothing: no write can store one.</remarks>
    public async ValueTask<IReadOnlyList<StoredGraphNode>> SearchIndexAsync(string label, string propertyKey, object? value,
        TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var result = new List<StoredGraphNode>();
        await foreach (var node in StreamIndexAsync(label, propertyKey, value, snapshot, cancellationToken).ConfigureAwait(false))
        { result.Add(node); }
        return result;
    }

    internal async IAsyncEnumerable<StoredGraphNode> StreamIndexAsync(string label, string propertyKey, object? value,
        TransactionSnapshot snapshot, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        Action? visit = null, Action<long>? reserve = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var definition = Definition(label, propertyKey, snapshot)
            ?? throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphStoreDropIndexAsyncFailure, label, propertyKey));
        if (!GraphRecordCodec.TryKey(value, out var key)) { yield break; }
        // Exact-key postings contain the scalar key and one identity suffix. Bound a full 64-entry cursor batch.
        reserve?.Invoke(4096L + 64L * (key.Length + 72));
        await using var cursor = ResolveIndex(definition.Id).OpenCursor(snapshot,
            new IndexKeyRange(Composite(key, 0), Composite(key, ulong.MaxValue), true, true), cancellationToken: cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            visit?.Invoke();
            if (ReadAt(cursor.CurrentEntryReference, snapshot)?.Record.Node is { } node
                && node.Labels.Contains(label, StringComparer.Ordinal) && node.Properties.TryGetValue(propertyKey, out var actual)
                && GraphRecordCodec.ScalarEquals(actual, value) && cursor.CurrentKey.Equals(Composite(key, node.Id)))
            { yield return node; }
        }
    }

    /// <summary>Scrubs unproven index writers after coordinator record recovery and before checkpoint.</summary>
    /// <param name="writers">Aborted or uncommitted writers.</param><param name="cancellationToken">Cancellation token.</param><returns>A task representing recovery.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="writers"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async ValueTask RecoverIndexesAsync(IReadOnlySet<TransactionSequence> writers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writers);
        using var bracket = _storage.BeginTransaction();
        await _indexes.PurgeWritersAsync(bracket, writers, cancellationToken).ConfigureAwait(false);
        SaveRegistrations(bracket);
        bracket.Commit();
    }

    private GraphRecord[] MutationDefinitions(TransactionContext context)
    {
        var latest = Definitions(Latest(context));
        if (context.IsolationLevel != IsolationLevel.Snapshot || _definitionIds.Count == latest.Length) { return latest; }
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
        foreach (ulong id in Ids(3))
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

    private async ValueTask EnsureAdjacencyAsync(TransactionContext context, CancellationToken cancellationToken)
    {
        if (!_indexes.TryGetIndex(adjacencyId, treeName, out _))
        {
            await _indexes.CreateIndexAsync(context, adjacencyId, new IndexDefinition(treeName), cancellationToken).ConfigureAwait(false);
        }
    }

    private BTreeIndex ResolveIndex(ulong id) => _indexes.TryGetIndex(id, treeName, out var index)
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
        try { ReclaimRetiredIndexes(bound, cancellationToken); }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure = ExceptionDispatchInfo.Capture(error); }
        try
        {
            pruned = await _indexes.PruneAsync(bound, cancellationToken).ConfigureAwait(false);
            AfterIndexPrune?.Invoke();
        }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure ??= ExceptionDispatchInfo.Capture(error); }
        try
        {
            RefreshRelationshipTypeCounts(cancellationToken);
            AfterRelationshipTypeCountRefresh?.Invoke();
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
                ExistingIndexes = registrations
            });
            _postings = PostingIndexManager.Create(_indexes, postings);
            _vectors = vectors is null ? null : HnswIndexManager.Create(_indexes, vectors);
            _hasSearchIndexes = postings.Count != 0 || vectors is not null;
            lock (_sync)
            {
                // Include dropped generations until their last reader releases the tree.
                bool points = false;
                foreach (ulong id in _definitionIds)
                {
                    if (_registrations.TryGetValue(id, out var entry) && entry.Root > 0 &&
                        _records.TryGetValue((3, id), out var versions) && versions.Head.Revision == 4)
                    { points = true; break; }
                }
                _hasPointIndexes = points;
            }
            // Labeled nodes and relationships require their persisted token trees; never reopen a graph
            // whose tree registration was lost, or treat a pre-index development file as empty.
            if (_labelTokens.Count != 0) { _ = ResolveIndex(labelsId); }
            if (_relationshipTypeTokens.Count != 0) { _ = ResolveIndex(relationshipTypesId); }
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
                root < 0 && (id <= 2 || id == adjacencyId || id == labelsId || id == relationshipTypesId)) { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationIdentityInvalid); }
            if (root > 0)
            {
                using var page = storage.PageManager.GetPage((PageId)root);
                if (page.Page.OwnerId != id) { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationIdentityInvalid); }
            }
            registrations.Add((new BTreeIndexRegistration(id, new IndexDefinition(treeName, kind switch
            { 6 => IndexKind.Hnsw, 5 => IndexKind.Posting, _ => IndexKind.BTree }), root), unit.PageId, unit.SlotIndex));
        }
        return registrations;
    }

    private void SaveRegistrations(StorageTransaction bracket)
    {
        foreach (var registration in _indexes.ExportRegistrations())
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
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.IndexUndo.DebugView))]
    private sealed class IndexUndo : RecordVersionIndex
    {
        private readonly GraphStore _store;
        private readonly ulong _id;

        /// <summary>Initializes a new instance of the <see cref="IndexUndo"/> class.</summary>
        /// <param name="store">The graph store whose index registry resolves the index.</param>
        /// <param name="id">The identity of the index the undo entries target.</param>
        public IndexUndo(GraphStore store, ulong id)
        {
            _store = store;
            _id = id;
        }

        public override bool Equals(object? obj) => obj is IndexUndo other && ReferenceEquals(_store, other._store) && _id == other._id;
        public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_store), _id);

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
            TransactionSequence writer, CancellationToken cancellationToken)
            => _store._indexes.TryGetIndex(_id, treeName, out var index)
                ? index.EraseAsync(transaction, new IndexKey(key), entryReference, writer, cancellationToken) : default;
        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
            TransactionSequence writer, CancellationToken cancellationToken)
            => _store._indexes.TryGetIndex(_id, treeName, out var index)
                ? index.ClearDeleterAsync(transaction, new IndexKey(key), entryReference, writer, cancellationToken) : default;

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.IndexUndo value)
            {
                _ = value;
            }
        }
    }
}
