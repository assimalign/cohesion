using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Storage;

/// <summary>Transactional graph records, label and relationship-type postings, adjacency, and exact or trigram node-property indexes over a shared coordinator.</summary>
/// <remarks>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> One sealed type with a private constructor
/// behind <see cref="Open"/>: it replaces the former <c>IGraphStore</c> interface, the
/// <c>GraphStore</c> static factory and their internal implementation (the triplet of
/// <c>database-area.md</c> rule 1).
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("GraphStore")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.DebugView))]
public sealed partial class GraphStore
{
    private static readonly string _errorGraphStoreEnsureUnchangedFailure = ErrorMessages.GraphStoreEnsureUnchangedFailure;

    private static readonly string _errorGraphStoreLockAsyncFailure2 = ErrorMessages.GraphStoreLockAsyncFailure2;

    private readonly GraphStorage _storage;
    private readonly TransactionCoordinator _coordinator;
    private readonly object _sync = new();
    private readonly Dictionary<(byte Kind, ulong Id), VersionChain> _records = new();

    // The identities of the index definitions among _records, so reading the definitions costs
    // their count rather than a pass over every node and relationship record.
    private readonly HashSet<ulong> _definitionIds = new();

    private GraphStore(GraphStorage storage, TransactionCoordinator coordinator)
    {
        _storage = storage;
        _coordinator = coordinator;
        _mutationGateFactory = CreateMutationGate;
        using var iterator = storage.GetUnitIterator(2);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            GraphRecordCodec.EnsureFormat(unit.Data.Span, unit.PageId, unit.SlotIndex);
            var (writer, deleter) = RecordVersionStamp.ReadStamps(unit.Data.Span);
            // After recovery, committed tombstones have no surviving readers. A
            // checkpoint may have captured purge partway through their chunks.
            if (deleter != TransactionSequence.None && IsOverflow(unit.Data.Span)) { continue; }
            var record = GraphRecordCodec.Decode(Expand(unit.Data, unit.PageId, unit.SlotIndex), unit.PageId, unit.SlotIndex);
            Add(record, GraphStorage.PackLocation(unit.PageId, unit.SlotIndex), writer, prune: false);
            if (record.Kind == 3) { _definitionIds.Add(record.Id); }
        }
        foreach (var key in _records.Keys.ToArray())
        {
            var versions = _records[key];
            if (versions.Older is null) { continue; }
            var ordered = new List<Reference> { versions.Head };
            for (var older = versions.Older; older is not null; older = older.Next) { ordered.Add(older.Reference); }
            ordered.Sort((left, right) => right.Revision.CompareTo(left.Revision));
            versions = new VersionChain { Head = ordered[0], RelationshipType = versions.RelationshipType };
            for (int i = ordered.Count - 1; i > 0; i--) { versions.Older = new History(ordered[i], versions.Older); }
            _records[key] = versions;
        }
        OpenIndexes();
        CollectAbandonedIndexOwners();
        storage.UndoScopesChanged = UndoScopesChanged;
        storage.UndoTransactionEnded = context => UndoScopesChanged(context.Sequence, false, _coordinator.VersionStore);
    }

    private Dictionary<ulong, RecordSpaceVersionStore>? _scopeWriters;
    internal RecordSpaceVersionStore? ScopeLedger(TransactionSequence writer)
        => Volatile.Read(ref _scopeWriters)?.GetValueOrDefault(writer.Value);
    // Test-only seam in the window after apply admission ends, before the caller resumes.
    internal Action? AfterApply { get; set; }

    private void UndoScopesChanged(TransactionSequence writer, bool active, RecordSpaceVersionStore ledger)
    {
        lock (_sync)
        {
            if (!active && (_scopeWriters is null || !_scopeWriters.ContainsKey(writer.Value))) { return; }
            // Published snapshots are immutable so statement publication needs no extra lock.
            var writers = _scopeWriters is null ? new Dictionary<ulong, RecordSpaceVersionStore>() : new(_scopeWriters);
            if (active) { writers[writer.Value] = ledger; }
            else { writers.Remove(writer.Value); }
            Volatile.Write(ref _scopeWriters, writers.Count == 0 ? null : writers);
        }
    }

    private RecordVersionIndex CaptureDirectoryUndo(GraphRecord record)
    {
        byte kind = record.Kind;
        ulong id = record.Id;
        var key = (kind, id);
        bool existed = _records.TryGetValue(key, out var before);
        bool definition = _definitionIds.Contains(id);
        var labels = record.Node?.Labels.Select(label => (Name: label,
            Tokens: _labelTokens.TryGetValue(label, out var tokens) ? new HashSet<Guid>(tokens) : null,
            Count: _labelCardinalities.GetValueOrDefault(label))).ToArray();
        string? type = record.Relationship?.Type;
        var typeTokens = type is not null && _relationshipTypeTokens.TryGetValue(type, out var known) ? new HashSet<Guid>(known) : null;
        long typeCount = type is not null ? _relationshipTypeCardinalities.GetValueOrDefault(type) : 0;
        return new DirectoryUndo(() =>
        {
            lock (_sync)
            {
                if (existed) { _records[key] = before; } else { _records.Remove(key); }
                if (kind == 3 && !definition) { _definitionIds.Remove(id); }
                if (labels is not null)
                {
                    foreach (var label in labels)
                    {
                        if (label.Tokens is null) { _labelTokens.Remove(label.Name); _labelCardinalities.Remove(label.Name); }
                        else { _labelTokens[label.Name] = new HashSet<Guid>(label.Tokens); _labelCardinalities[label.Name] = label.Count; }
                    }
                }
                if (type is not null)
                {
                    if (typeTokens is null) { _relationshipTypeTokens.Remove(type); _relationshipTypeCardinalities.Remove(type); }
                    else { _relationshipTypeTokens[type] = new HashSet<Guid>(typeTokens); _relationshipTypeCardinalities[type] = typeCount; }
                }
            }
        });
    }

    [System.Diagnostics.DebuggerDisplay("DirectoryUndo")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(DirectoryUndo.DebugView))]
    private sealed class DirectoryUndo : RecordVersionIndex
    {
        private readonly Action _restore;
        internal DirectoryUndo(Action restore) { _restore = restore; }
        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        { _restore(); return default; }
        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken) => default;
        protected override void OnStatementRolledBackCore() => _restore();
        private sealed class DebugView { public DebugView(DirectoryUndo value) { _ = value; } }
    }

    /// <summary>Loads graph directories and physical B+Tree registrations.</summary>
    /// <param name="storage">Graph file set.</param><param name="coordinator">Coordinator bound to the same file set.</param><returns>The graph store.</returns>
    /// <exception cref="ArgumentNullException">A required dependency is null.</exception>
    /// <exception cref="IndexFormatException">An index tree is in another B-tree page format.</exception>
    /// <exception cref="StorageCorruptionException">A graph record is malformed, uses an unsupported format, or an unknown index-owner page fails checksum verification.</exception>
    public static GraphStore Open(GraphStorage storage, TransactionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(coordinator);
        return new GraphStore(storage, coordinator);
    }

    /// <summary>
    /// Checks graph record format 6, physical index-definition discriminators and recovered
    /// retirement-receipt liveness, and that every registered tree is in the B-tree page format
    /// this engine reads (<see cref="BTreeIndexManager.FormatVersion"/>), reading record
    /// headers, registrations and each tree's root page. An engine calls it before the
    /// coordinator's recovery scrub, so a database whose indexes it cannot read is
    /// refused before any write, using Storage's recovered read-only view when replay is needed (#1744).
    /// <see cref="Open"/> checks again as it
    /// attaches the trees. Registration records carry no MVCC stamps, so they read the
    /// same before and after the scrub.
    /// </summary>
    /// <param name="storage">Graph file set.</param>
    /// <exception cref="ArgumentNullException"><paramref name="storage"/> is null.</exception>
    /// <exception cref="IndexFormatException">An index tree is in another B-tree page format.</exception>
    /// <exception cref="StorageCorruptionException">A graph record or registration has an unsupported format (<c>CG06017</c>), or a persisted index registration is malformed.</exception>
    public static void EnsureIndexFormat(GraphStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var registrations = ReadRegistrations(storage);
        HashSet<ulong>? retiring = null;
        foreach (var entry in registrations)
        {
            if (entry.Registration.RootPageId < 0)
            { (retiring ??= new HashSet<ulong>()).Add(entry.Registration.ObjectId); }
        }
        // Classify lifecycle records without scrubbing: an abandoned DROP's deleter will
        // be cleared by recovery, so its definition must already protect the receipt here.
        var aborted = retiring is null ? null
            : TransactionRecovery.Analyze(storage.WriteAheadJournal, storage.CheckpointActiveTransactions).Aborted;
        using var records = storage.GetUnitIterator(2);
        while (records.MoveNext())
        {
            var record = records.Current;
            GraphRecordCodec.EnsureFormat(record.Data.Span, record.PageId, record.SlotIndex);
            if (retiring is not null && record.Data.Length >= 34 && record.Data.Span[16] == 3 &&
                retiring.Contains(BinaryPrimitives.ReadUInt64LittleEndian(record.Data.Span.Slice(18))) &&
                !aborted!.Contains(RecordVersionStamp.ReadStamps(record.Data.Span).Writer))
            {
                var (_, deleter) = RecordVersionStamp.ReadStamps(record.Data.Span);
                if (deleter == TransactionSequence.None || aborted.Contains(deleter))
                { throw new StorageCorruptionException(record.PageId, record.SlotIndex, ErrorMessages.RegistrationIdentityInvalid); }
            }
        }
        BTreeIndexManager.EnsureFormat(storage, registrations.Where(entry => entry.Registration.RootPageId > 0 &&
            entry.Registration.Definition.Kind == IndexKind.BTree).Select(entry => entry.Registration));
        PostingIndexManager.EnsureFormat(storage, registrations.Where(entry => entry.Registration.RootPageId > 0 &&
            entry.Registration.Definition.Kind == IndexKind.Posting).Select(entry => PostingRegistration(entry.Registration)));
        HnswIndexManager.EnsureFormat(storage, registrations.Where(entry => entry.Registration.RootPageId > 0 &&
            entry.Registration.Definition.Kind == IndexKind.Hnsw).Select(entry => VectorRegistration(entry.Registration)));
    }

    /// <summary>Creates a node and maintains its label and property indexes.</summary>
    /// <param name="labelIds">The nonempty catalog identity for each label. The caller resolves these identities from the catalog.</param>
    /// <param name="node">The complete node with an identity reserved from the backing storage.</param><param name="context">Owning transaction.</param><param name="cancellationToken">Cancellation token.</param><returns>The created node.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="node"/> has null labels or properties, or <paramref name="labelIds"/> or <paramref name="context"/> is null.</exception>
    /// <exception cref="ArgumentException">The identity already exists, a label or property key is null or whitespace, a label has no nonempty catalog identity, or a property value is not a supported scalar.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The identity is zero.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="GraphElementTooLargeException">The labels and properties exceed one graph record, or an indexed property value exceeds the index key.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended while waiting for its writer lock.</exception>
    public ValueTask<StoredGraphNode> CreateNodeAsync(StoredGraphNode node,
        IReadOnlyDictionary<string, Guid> labelIds, TransactionContext context, CancellationToken cancellationToken = default)
        => CreateNodeAsync(node, labelIds, context, cancellationToken, null, null);

    internal async ValueTask<StoredGraphNode> CreateNodeAsync(StoredGraphNode node,
        IReadOnlyDictionary<string, Guid> labelIds, TransactionContext context, CancellationToken cancellationToken,
        Action<int>? visit, Action<long>? reserve)
    {
        ArgumentNullException.ThrowIfNull(labelIds);
        ArgumentNullException.ThrowIfNull(node.Labels);
        ArgumentNullException.ThrowIfNull(node.Properties);
        ArgumentOutOfRangeException.ThrowIfZero(node.Id);
        foreach (string label in node.Labels) { ArgumentException.ThrowIfNullOrWhiteSpace(label); }
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        EnsureNew(1, node.Id);
        var proposed = new GraphRecord(1, node.Id, new StoredGraphNode(node.Id,
            node.Labels.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), node.Properties));
        proposed = proposed with { LabelIds = ResolveLabelIds(proposed.Node!.Value.Labels, labelIds) };
        byte[] bytes = await EncodeAsync(proposed, context.Sequence).ConfigureAwait(false);
        var record = GraphRecordCodec.Decode(bytes); // Own immutable copies, never retain caller dictionaries.
        node = record.Node!.Value;
        var indexes = MutationDefinitions(context);
        var changes = HasTextIndexes ? TextChanges(indexes, node, cancellationToken, reserve, visit)
            : indexes.Where(index => node.Labels.Contains(index.Label!, StringComparer.Ordinal)
                && node.Properties.ContainsKey(index.PropertyKey!))
                .Select(index => (index.Id, Key: Composite(GraphRecordCodec.Key(node.Properties[index.PropertyKey!]), node.Id))).ToArray();
        bool published = false;
        ulong inserted = await ApplyInsertAsync(context, async bracket =>
        {
            if (record.LabelIds!.Length != 0) { await EnsureLabelsAsync(context, cancellationToken).ConfigureAwait(false); }
            var location = Insert(bracket, bytes, context);
            await InsertLabelsAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            foreach (var change in changes)
            {
                await InsertIndexAsync(change.Id, change.Key, location, context, cancellationToken).ConfigureAwait(false);
            }
            SaveRegistrations(bracket);
            published = PublishMarked(record, location, context.Sequence);
            return location;
        }, record, visit, reserve, cancellationToken).ConfigureAwait(false);
        if (!published) { Add(record, inserted, context.Sequence); }
        return node;
    }

    /// <summary>Finds a node visible to a snapshot.</summary>
    /// <param name="id">Node identity.</param><param name="snapshot">Visibility snapshot.</param><returns>The visible node or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    public StoredGraphNode? FindNode(ulong id, TransactionSnapshot snapshot) => Find(1, id, snapshot)?.Record.Node;

    /// <summary>Finds a visible relationship.</summary>
    /// <param name="id">Relationship identity.</param><param name="snapshot">Visibility snapshot.</param><returns>The visible relationship or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    public StoredGraphRelationship? FindRelationship(ulong id, TransactionSnapshot snapshot) => Find(2, id, snapshot)?.Record.Relationship;

    // MERGE freshness uses the physical version, so a replacement that restores the same
    // values still invalidates an older Snapshot decision. No extra work on ordinary reads.
    internal (TransactionSequence Writer, ulong Revision)? MergeVersion(bool node, ulong id, TransactionSnapshot snapshot)
    {
        var found = Find(node ? (byte)1 : (byte)2, id, snapshot);
        return found is null ? null : (found.Value.Reference.Writer, found.Value.Reference.Revision);
    }

    /// <summary>Enumerates visible nodes in identity order, seeking MVCC label postings when a label is specified.</summary>
    /// <param name="label">Optional label.</param><param name="snapshot">Visibility snapshot.</param><returns>The visible nodes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="StorageCorruptionException">A selected record or label posting is malformed, or a required tree is missing.</exception>
    public IReadOnlyList<StoredGraphNode> GetNodes(string? label, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (label is not null) { return ScanLabel(label, snapshot); }
        return Ids(1).Select(id => FindNode(id, snapshot)).Where(node => node.HasValue)
            .Select(node => node!.Value).OrderBy(node => node.Id).ToArray();
    }

    // Retained posting ranges include historical names. Only a visible member proves a violation.
    internal string[] GetStoredTokenNames(bool relationships, CancellationToken token, Action visit, Action<long> reserve)
    {
        lock (_sync)
        {
            var directory = relationships ? _relationshipTypeTokens : _labelTokens;
            reserve(32L + 8L * directory.Count);
            var names = new string[directory.Count];
            int i = 0;
            foreach (string name in directory.Keys)
            {
                token.ThrowIfCancellationRequested();
                visit();
                names[i++] = name;
            }
            return names;
        }
    }

    internal IEnumerable<StoredGraphNode> StreamNodesForClosedType(TransactionSnapshot snapshot, CancellationToken token,
        Action visit, Action<long> reserve)
    {
        // Validate in directory order. The close proof needs neither a sorted result nor
        // a copy of unrelated element identities. Charge even historical directory keys.
        reserve(64);
        var ids = new List<ulong>();
        lock (_sync)
        {
            foreach (var key in _records.Keys)
            {
                token.ThrowIfCancellationRequested();
                visit();
                if (key.Kind != 1) { continue; }
                reserve(16);
                ids.Add(key.Id);
            }
        }
        foreach (ulong id in ids)
        {
            token.ThrowIfCancellationRequested();
            visit();
            if (FindNode(id, snapshot) is { } node) { yield return node; }
        }
    }

    internal IEnumerable<StoredGraphNode> StreamAllNodes(TransactionSnapshot snapshot, CancellationToken token,
        Action visit, Action<long> reserve)
    {
        var ids = Ids(1, reserve);
        Array.Sort(ids);
        foreach (ulong id in ids)
        {
            token.ThrowIfCancellationRequested();
            visit();
            if (FindNode(id, snapshot) is { } node) { yield return node; }
        }
    }

    /// <summary>Atomically creates a relationship, its type posting and both endpoint adjacency entries.</summary>
    /// <param name="relationship">The complete relationship with an identity reserved from the backing storage.</param>
    /// <param name="typeId">The stable catalog identity of the relationship type; never a name hash. The store does not verify that this identity matches <c>relationship.Type</c>; the engine resolves it from the catalog.</param>
    /// <param name="context">Owning transaction.</param><param name="cancellationToken">Cancellation token.</param><returns>The created relationship.</returns>
    /// <exception cref="InvalidOperationException">An endpoint does not exist in the latest committed view, or <paramref name="context"/> is not active.</exception>
    /// <exception cref="TransactionAbortedException">An endpoint was deleted after the transaction snapshot, or the transaction ended while waiting for its writer lock.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="relationship"/> has null properties, or <paramref name="context"/> is null.</exception>
    /// <exception cref="ArgumentException">The identity already exists, the type identity is empty, the type or a property key is null or whitespace, or a property value is not a supported scalar.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The identity is zero.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="GraphElementTooLargeException">The type and properties exceed one graph record.</exception>
    public ValueTask<StoredGraphRelationship> CreateRelationshipAsync(StoredGraphRelationship relationship, Guid typeId,
        TransactionContext context, CancellationToken cancellationToken = default)
        => CreateRelationshipAsync(relationship, typeId, context, cancellationToken, null);

    internal async ValueTask<StoredGraphRelationship> CreateRelationshipAsync(StoredGraphRelationship relationship, Guid typeId,
        TransactionContext context, CancellationToken cancellationToken, Action<StoredGraphNode, StoredGraphNode>? validateEndpoints,
        Action<int>? visit = null, Action<long>? reserve = null)
    {
        if (typeId == Guid.Empty) { throw new ArgumentException(ErrorMessages.RelationshipTypeIdInvalid, nameof(typeId)); }
        ArgumentException.ThrowIfNullOrWhiteSpace(relationship.Type);
        ArgumentNullException.ThrowIfNull(relationship.Properties);
        ArgumentOutOfRangeException.ThrowIfZero(relationship.Id);
        ulong sourceId = relationship.SourceId, targetId = relationship.TargetId;
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        var latest = Latest(context);
        if (FindNode(sourceId, latest) is null && FindNode(sourceId, context.Snapshot) is not null ||
            FindNode(targetId, latest) is null && FindNode(targetId, context.Snapshot) is not null)
        { throw new TransactionAbortedException(ErrorMessages.EndpointDeleted); }
        var source = FindNode(sourceId, latest);
        var target = FindNode(targetId, latest);
        if (source is null || target is null)
        {
            throw new InvalidOperationException(ErrorMessages.StoreCreateRelationshipAsyncFailure);
        }
        validateEndpoints?.Invoke(source.Value, target.Value);
        ulong id = relationship.Id;
        EnsureNew(2, id);
        byte[] bytes = await EncodeAsync(new GraphRecord(2, id, Relationship: relationship, TypeId: typeId), context.Sequence).ConfigureAwait(false);
        var record = GraphRecordCodec.Decode(bytes);
        bool published = false;
        ulong inserted = await ApplyAsync(context, async bracket =>
        {
            await EnsureAdjacencyAsync(context, cancellationToken).ConfigureAwait(false);
            await EnsureRelationshipTypesAsync(context, cancellationToken).ConfigureAwait(false);
            var location = Insert(bracket, bytes, context);
            await InsertAdjacencyAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            await InsertRelationshipTypeAsync(record, location, context, cancellationToken).ConfigureAwait(false);
            await ChangeSearchIndexesAsync(record, location, true, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            SaveRegistrations(bracket);
            published = PublishMarked(record, location, context.Sequence);
            return location;
        }, cancellationToken).ConfigureAwait(false);
        if (!published) { Add(record, inserted, context.Sequence); }
        return record.Relationship!.Value;
    }

    /// <summary>Seeks the shared B+Tree for a node's incident relationships; self-loops appear once.</summary>
    /// <param name="nodeId">Node identity.</param><param name="snapshot">Visibility snapshot.</param><param name="cancellationToken">Cancellation token.</param><returns>Visible incident relationships ordered by identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async ValueTask<IReadOnlyList<StoredGraphRelationship>> GetIncidentAsync(ulong nodeId, TransactionSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        var result = new List<StoredGraphRelationship>();
        await foreach (var edge in GetIncidentAsync(nodeId, GraphIncidentDirection.Both, null, snapshot, cancellationToken).ConfigureAwait(false))
        { result.Add(edge); }
        result.Sort(static (left, right) => left.Id.CompareTo(right.Id));
        return result;
    }

    // Instance counters for deterministic complexity tests; no process-global telemetry.
    private long _incidentRecordsDecoded;
    private long _incidentRangeSeeks;
    internal long IncidentRangeSeeks => Interlocked.Read(ref _incidentRangeSeeks);
    internal long IncidentRecordsDecoded => Interlocked.Read(ref _incidentRecordsDecoded);

    // Discover only the types present at this endpoint. Jump past each whole type run
    // instead of enumerating its degree or probing every type in the database catalog.
    internal async IAsyncEnumerable<(Guid Type, ulong HeadId)> GetIncidentTypesAsync(ulong nodeId, GraphIncidentDirection direction,
        TransactionSnapshot snapshot, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_indexes.TryGetIndex(adjacencyId, treeName, out var index)) { yield break; }
        var low = AdjacencyKey(nodeId, direction, Guid.Empty, 0);
        var high = AdjacencyKey(nodeId, direction, _maximumTypeId, ulong.MaxValue);
        bool inclusive = true;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var cursor = index.OpenCursor(snapshot, new IndexKeyRange(low, high, inclusive, true),
                cancellationToken: cancellationToken);
            if (!await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false)) { yield break; }
            var key = cursor.CurrentKey.Encoded.Span;
            if (key.Length != 33) { throw new StorageCorruptionException(ErrorMessages.AdjacencyKeyInvalid); }
            Guid type = new(key.Slice(9, 16), bigEndian: true);
            yield return (type, BinaryPrimitives.ReadUInt64BigEndian(key.Slice(25)));
            if (type == _maximumTypeId) { yield break; }
            low = AdjacencyKey(nodeId, direction, type, ulong.MaxValue);
            inclusive = false;
        }
    }

    /// <summary>Streams visible relationships from indexed endpoint, direction and catalog-type ranges.</summary>
    /// <param name="nodeId">Incident node identity.</param>
    /// <param name="direction">Direction relative to the incident node.</param>
    /// <param name="typeIds">Catalog type identities, or null for all types; an empty collection matches nothing.</param>
    /// <param name="snapshot">Visibility snapshot, retained by the caller throughout enumeration.</param>
    /// <param name="cancellationToken">Cancels seeking and reading, including an empty lookup.</param>
    /// <returns>Visible relationships, each identity once; ordering is unspecified across ranges.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="direction"/> is undefined.</exception>
    /// <exception cref="StorageCorruptionException">A selected relationship record or adjacency key is malformed.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <remarks>Enumeration owns only B+Tree cursors. Disposal, cancellation and caller exceptions close them without taking a graph writer lock.</remarks>
    public async IAsyncEnumerable<StoredGraphRelationship> GetIncidentAsync(ulong nodeId, GraphIncidentDirection direction,
        IReadOnlyCollection<Guid>? typeIds, TransactionSnapshot snapshot,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var edge in StreamIncidentRangeAsync(nodeId, direction, typeIds, snapshot, null, cancellationToken).ConfigureAwait(false))
        { yield return edge; }
    }

    internal async IAsyncEnumerable<StoredGraphRelationship> StreamIncidentRangeAsync(ulong nodeId, GraphIncidentDirection direction,
        IReadOnlyCollection<Guid>? typeIds, TransactionSnapshot snapshot, Action<ulong>? reserve,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!(direction is GraphIncidentDirection.Both or GraphIncidentDirection.Outgoing or GraphIncidentDirection.Incoming)) { throw new ArgumentOutOfRangeException(nameof(direction)); }
        cancellationToken.ThrowIfCancellationRequested();
        if (typeIds is { Count: 0 } || !_indexes.TryGetIndex(adjacencyId, treeName, out var index)) { yield break; }
        // Copy the caller's selection once; duplicate type ids must not duplicate visits.
        var types = typeIds?.Distinct().ToArray();
        foreach (var selected in direction == GraphIncidentDirection.Both
            ? new[] { GraphIncidentDirection.Outgoing, GraphIncidentDirection.Incoming } : new[] { direction })
        {
            foreach (Guid? type in types is null ? new Guid?[] { null } : types.Select(id => (Guid?)id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var low = AdjacencyKey(nodeId, selected, type ?? Guid.Empty, 0);
                var high = AdjacencyKey(nodeId, selected, type ?? _maximumTypeId, ulong.MaxValue);
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref _incidentRangeSeeks);
                await using var cursor = index.OpenCursor(snapshot, new IndexKeyRange(low, high, true, true), cancellationToken: cancellationToken);
                while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = cursor.CurrentKey.Encoded.Span;
                    if (key.Length != 33) { throw new StorageCorruptionException(ErrorMessages.AdjacencyKeyInvalid); }
                    ulong id = BinaryPrimitives.ReadUInt64BigEndian(key.Slice(25));
                    reserve?.Invoke(id); // Charge the head before record decoding, including merge initialization.
                    cancellationToken.ThrowIfCancellationRequested();
                    var found = ReadAt(cursor.CurrentEntryReference, snapshot,
                        direction == GraphIncidentDirection.Both && selected == GraphIncidentDirection.Incoming ? nodeId : null);
                    if (found?.Record.Relationship is not { } edge) { continue; }
                    Interlocked.Increment(ref _incidentRecordsDecoded);
                    if (id != edge.Id || new Guid(key.Slice(9, 16), bigEndian: true) != found.Value.Record.TypeId ||
                        (selected == GraphIncidentDirection.Outgoing ? edge.SourceId : edge.TargetId) != nodeId) { continue; }
                    yield return edge;
                }
            }
        }
    }

    /// <summary>Deletes a node, atomically cascading incident relationships when requested.</summary>
    /// <param name="id">Node identity.</param><param name="detach">Whether to cascade relationships.</param><param name="context">Owning transaction.</param><param name="cancellationToken">Cancellation token.</param><returns>A task representing deletion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException">A connected node is deleted without detach, or <paramref name="context"/> is not active.</exception>
    /// <exception cref="TransactionAbortedException">The node or its incident relationships changed after the snapshot, or the transaction ended while waiting for its writer lock.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public ValueTask DeleteNodeAsync(ulong id, bool detach, TransactionContext context, CancellationToken cancellationToken = default)
        => DeleteNodeAsync(id, detach, context, cancellationToken, null, null);

    internal async ValueTask DeleteNodeAsync(ulong id, bool detach, TransactionContext context, CancellationToken cancellationToken,
        Action<int>? visit, Action<long>? reserve)
    {
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        EnsureUnchanged(1, id, context);
        var node = Find(1, id, context.Snapshot);
        if (node is null) { return; }
        var incident = await GetIncidentAsync(id, Latest(context), cancellationToken).ConfigureAwait(false);
        foreach (var relationship in incident) { EnsureUnchanged(2, relationship.Id, context); }
        if (incident.Count != 0 && !detach) { throw new InvalidOperationException(ErrorMessages.ConnectedNodeDeletion); }
        var indexes = MutationDefinitions(context);
        await ApplyAsync(context, async bracket =>
        {
            foreach (var relationship in incident)
            {
                await RemoveRelationshipAsync(Find(2, relationship.Id, context.Snapshot)!.Value, bracket, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            }
            var stored = node.Value.Record.Node!.Value;
            foreach (var definition in indexes)
            {
                if (stored.Labels.Contains(definition.Label!, StringComparer.Ordinal) && stored.Properties.TryGetValue(definition.PropertyKey!, out var value))
                {
                    foreach (var key in PropertyKeys(definition, value, stored.Id, cancellationToken, reserve, visit))
                    { await DeleteIndexEntryAsync(definition.Id, key, node.Value.Reference.Location, context, cancellationToken).ConfigureAwait(false); }
                }
            }
            await ChangeSearchIndexesAsync(node.Value.Record, node.Value.Reference.Location, false, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            await DeleteLabelsAsync(node.Value.Record, node.Value.Reference.Location, context, cancellationToken).ConfigureAwait(false);
            Tombstone(bracket, node.Value.Reference, context);
            SaveRegistrations(bracket);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a relationship, its type posting and its adjacency entries atomically.</summary>
    /// <param name="id">Relationship identity.</param><param name="context">Owning transaction.</param><param name="cancellationToken">Cancellation token.</param><returns>A task representing deletion.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="TransactionAbortedException">The relationship changed after the transaction snapshot, or the transaction ended while waiting for its writer lock.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public ValueTask DeleteRelationshipAsync(ulong id, TransactionContext context, CancellationToken cancellationToken = default)
        => DeleteRelationshipAsync(id, context, cancellationToken, null, null);

    internal async ValueTask DeleteRelationshipAsync(ulong id, TransactionContext context, CancellationToken cancellationToken,
        Action<int>? visit, Action<long>? reserve)
    {
        using var mutation = await EnterMutationAsync(context, cancellationToken).ConfigureAwait(false);
        context = mutation.RefreshSnapshot(context);
        EnsureUnchanged(2, id, context);
        if (Find(2, id, context.Snapshot) is not { } relationship) { return; }
        await ApplyAsync(context, async bracket =>
        {
            await RemoveRelationshipAsync(relationship, bracket, context, cancellationToken, visit, reserve).ConfigureAwait(false);
            SaveRegistrations(bracket);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask RemoveRelationshipAsync(Found found, StorageTransaction bracket,
        TransactionContext context, CancellationToken cancellationToken, Action<int>? visit, Action<long>? reserve)
    {
        await ChangeSearchIndexesAsync(found.Record, found.Reference.Location, false, context, cancellationToken, visit, reserve).ConfigureAwait(false);
        var relationship = found.Record.Relationship!.Value;
        await DeleteIndexEntryAsync(adjacencyId, AdjacencyKey(relationship.SourceId, GraphIncidentDirection.Outgoing, found.Record.TypeId, relationship.Id), found.Reference.Location, context, cancellationToken).ConfigureAwait(false);
        await DeleteIndexEntryAsync(adjacencyId, AdjacencyKey(relationship.TargetId, GraphIncidentDirection.Incoming, found.Record.TypeId, relationship.Id), found.Reference.Location, context, cancellationToken).ConfigureAwait(false);
        await DeleteRelationshipTypeAsync(found.Record, found.Reference.Location, context, cancellationToken).ConfigureAwait(false);
        Tombstone(bracket, found.Reference, context);
    }

    private void EnsureNew(byte kind, ulong id)
    {
        lock (_sync)
        {
            if (_records.ContainsKey((kind, id))) { throw new ArgumentException(ErrorMessages.IdentityAlreadyExists); }
        }
    }

    private ulong Insert(StorageTransaction bracket, byte[] bytes, TransactionContext context)
    {
        if (bytes.Length > Assimalign.Cohesion.Database.Storage.Units.SlottedPage.MaxRecordSize)
        { bytes = Spill(bracket, bytes, context); }
        var location = _storage.InsertOwned(bracket, 2, bytes);
        _coordinator.VersionStore.RecordCreated(context.Sequence, location.PageId, location.SlotIndex);
        return GraphStorage.PackLocation(location.PageId, location.SlotIndex);
    }

    private void Tombstone(StorageTransaction bracket, Reference reference, TransactionContext context)
    {
        var bytes = _storage.ReadEntry(reference.PageId, reference.SlotIndex);
        _storage.UpdateEntry(bracket, reference.PageId, reference.SlotIndex, RecordVersionStamp.WithDeleter(bytes.Span, context.Sequence));
        _coordinator.VersionStore.RecordTombstoned(context.Sequence, reference.PageId, reference.SlotIndex);
        if (IsOverflow(bytes.Span))
        { WalkChain(bytes.Span, reference.PageId, reference.SlotIndex, bracket, context.Sequence); }
    }

    private bool PublishMarked(GraphRecord record, ulong location, TransactionSequence writer)
    {
        var writers = Volatile.Read(ref _scopeWriters);
        if (writers is null || !writers.TryGetValue(writer.Value, out var ledger)) { return false; }
        Add(record, location, writer, ledger: ledger);
        return true;
    }

    private void Add(GraphRecord record, ulong location, TransactionSequence writer, bool prune = true, RecordSpaceVersionStore? ledger = null)
    {
        var (page, slot) = GraphStorage.UnpackLocation(location);
        lock (_sync)
        {
            bool marked = ledger is not null;
            // Refusal must precede any directory mutation.
            if (marked) { ledger!.RecordIndexEntryCreated(writer, CaptureDirectoryUndo(record), ReadOnlyMemory<byte>.Empty, 0); }
            RememberLabels(record);
            RememberRelationshipType(record);
            var next = new Reference(page, slot, writer, record.Revision);
            if (!_records.TryGetValue((record.Kind, record.Id), out var versions))
            { versions = new VersionChain { Head = next }; }
            else
            {
                if (prune && !marked) { Sweep(ref versions, record.Kind, record.Id); }
                versions.Older = new History(versions.Head, versions.Older);
                versions.Head = next;
            }
            versions.RelationshipType = record.Relationship?.Type;
            _records[(record.Kind, record.Id)] = versions;
            if (record.Kind == 3)
            {
                _definitionIds.Add(record.Id);
                if (record.Revision == 4) { _hasPointIndexes = true; }
            }
        }
    }

    private ulong[] Ids(byte kind, Action<long>? reserve = null)
    {
        lock (_sync)
        {
            if (reserve is not null)
            { reserve(32 + 8L * (kind == 3 ? _definitionIds.Count : _records.Keys.Count(key => key.Kind == kind))); }
            return kind == 3 ? _definitionIds.ToArray() : _records.Keys.Where(key => key.Kind == kind).Select(key => key.Id).ToArray();
        }
    }

    private Found? Find(byte kind, ulong id, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            if (!_records.TryGetValue((kind, id), out var versions)) { return null; }
            History? current = null, previous = null;
            var reference = versions.Head;
            while (true)
            {
                if (TryRead(reference, kind, id, out var bytes))
                {
                    var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
                    if (snapshot.IsVisible(writer) && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter)))
                    { return new Found(reference, DecodeRead(bytes, reference.PageId, reference.SlotIndex)); }
                    if (current is not null) { previous = current; }
                }
                else
                {
                    versions.SweepPrevious = null;
                    if (current is null)
                    {
                        if (versions.Older is null) { _records.Remove((kind, id)); return null; }
                        versions.Head = versions.Older.Reference;
                        versions.Older = versions.Older.Next;
                        _records[(kind, id)] = versions;
                        reference = versions.Head;
                        continue;
                    }
                    if (previous is null) { versions.Older = current.Next; }
                    else { previous.Next = current.Next; }
                    _records[(kind, id)] = versions;
                }
                current = current is null ? versions.Older : current.Next;
                if (current is null) { return null; }
                reference = current.Reference;
            }
        }
    }

    private bool TryRead(Reference reference, byte kind, ulong id, out ReadOnlyMemory<byte> bytes)
    {
        if (!_storage.TryReadRecord(reference.PageId, reference.SlotIndex, 2, out bytes)) { return false; }
        GraphRecordCodec.EnsureFormat(bytes.Span, reference.PageId, reference.SlotIndex);
        if (bytes.Length < 34) { throw new StorageCorruptionException(reference.PageId, reference.SlotIndex, ErrorMessages.RecordTruncated); }
        byte storedKind = bytes.Span[16];
        ulong storedId = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Span.Slice(18, 8));
        if (storedKind is < 1 or > 3 || storedId == 0)
        {
            throw new StorageCorruptionException(reference.PageId, reference.SlotIndex, string.Format(
                System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RecordHeaderInvalid,
                storedKind, storedId));
        }
        return RecordVersionStamp.ReadStamps(bytes.Span).Writer == reference.Writer && storedKind == kind && storedId == id;
    }

    private void Sweep(ref VersionChain versions, byte kind, ulong id)
    {
        // Advance a rotating cursor, bounding publication work independently of history length.
        for (int i = 0; i < 4; i++)
        {
            var previous = versions.SweepPrevious;
            var current = previous is null ? versions.Older : previous.Next;
            if (current is null) { versions.SweepPrevious = null; break; }
            if (TryRead(current.Reference, kind, id, out _)) { versions.SweepPrevious = current; }
            else if (previous is null) { versions.Older = current.Next; }
            else { previous.Next = current.Next; }
        }
    }

    // The common single-version identity stores its reference directly in the dictionary.
    [global::System.Diagnostics.DebuggerDisplay("VersionChain")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.VersionChain.DebugView))]
    private struct VersionChain
    {
        internal Reference Head;
        internal History? Older;
        internal History? SweepPrevious;
        // A relationship's type is immutable across all versions of its identity.
        internal string? RelationshipType;

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.VersionChain value)
            {
                _ = value;
            }
        }
    }

    [global::System.Diagnostics.DebuggerDisplay("History")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.History.DebugView))]
    private sealed class History
    {
        internal readonly Reference Reference;
        internal History? Next;
        internal History(Reference reference, History? next) { Reference = reference; Next = next; }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.History value)
            {
                _ = value;
            }
        }
    }

    private Found? ReadAt(ulong location, TransactionSnapshot snapshot, ulong? skipSourceId = null)
    {
        var (page, slot) = GraphStorage.UnpackLocation(location);
        // A reclaimed location reads as a stale reference; CRC and I/O errors propagate (#1342).
        if (!_storage.TryReadRecord(page, slot, 2, out var bytes)) { return null; }
        if (bytes.Length < 26) { throw new StorageCorruptionException(page, slot, ErrorMessages.RecordTruncated); }
        var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
        if (!snapshot.IsVisible(writer) || (deleter != TransactionSequence.None && snapshot.IsVisible(deleter))) { return null; }
        GraphRecordCodec.EnsureFormat(bytes.Span, page, slot);
        // Both already returned self-loops in its outgoing pass. Inspect the fixed source
        // field instead of retaining a set proportional to the outgoing degree or decoding twice.
        if (skipSourceId is { } source && bytes.Length >= 50 && bytes.Span[16] == 2 &&
            BinaryPrimitives.ReadUInt64LittleEndian(bytes.Span.Slice(34, 8)) == source) { return null; }
        var record = DecodeRead(bytes, page, slot);
        return new Found(new Reference(page, slot, writer, record.Revision), record);
    }

    private async ValueTask LockAsync(TransactionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.State != TransactionState.Active) { throw new InvalidOperationException(ErrorMessages.GraphStoreLockAsyncFailure); }
        await _coordinator.LockManager.AcquireAsync(context.Sequence, LockResource.Database(), LockMode.Exclusive, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.State != TransactionState.Active)
            {
                throw new TransactionAbortedException(_errorGraphStoreLockAsyncFailure2);
            }
        }
        catch
        {
            _coordinator.LockManager.ReleaseAll(context.Sequence);
            throw;
        }
    }

    private TransactionSnapshot Latest(TransactionContext context) => new(context.Sequence, TransactionSequence.None,
        new TransactionSequence(ulong.MaxValue), _coordinator.GetOpenContexts().Where(item => item.State == TransactionState.Active).Select(item => item.Sequence));

    private void EnsureUnchanged(byte kind, ulong id, TransactionContext context)
    {
        var prior = Find(kind, id, context.Snapshot);
        var latest = Find(kind, id, Latest(context));
        if (prior?.Reference != latest?.Reference)
        {
            throw new TransactionAbortedException(_errorGraphStoreEnsureUnchangedFailure);
        }
    }

    private async ValueTask<T> ApplyAsync<T>(TransactionContext context, Func<StorageTransaction, ValueTask<T>> apply, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _coordinator.ApplyStatementAsync(context, apply, durable: false, cancellationToken: cancellationToken).ConfigureAwait(false);
            AfterApply?.Invoke();
            return result;
        }
        catch { OpenIndexes(); throw; }
    }

    // Keep the ordinary-write helper's signature and state machine unchanged. Builds alone
    // need durable intermediate brackets; carrying that flag through every write affects JIT code.
    private async ValueTask<T> ApplyIndexBuildAsync<T>(TransactionContext context, Func<StorageTransaction, ValueTask<T>> apply, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _coordinator.ApplyStatementAsync(context, apply, durable: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            AfterApply?.Invoke();
            return result;
        }
        catch { OpenIndexes(); throw; }
    }

    [global::System.Diagnostics.DebuggerDisplay("Reference")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.Reference.DebugView))]
    private readonly record struct Reference(PageId PageId, int SlotIndex, TransactionSequence Writer, ulong Revision)
    {
        internal ulong Location => GraphStorage.PackLocation(PageId, SlotIndex);

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.Reference _target;

            public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore.Reference value)
            {
                _target = value;
            }

            public global::Assimalign.Cohesion.Database.Storage.PageId PageId => _target.PageId;
            public int SlotIndex => _target.SlotIndex;
            public global::Assimalign.Cohesion.Database.Transactions.TransactionSequence Writer => _target.Writer;
            public ulong Revision => _target.Revision;
        }
    }

    private readonly record struct Found(Reference Reference, GraphRecord Record);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Graph.Storage.GraphStore value)
        {
            _ = value;
        }
    }
}
