using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphStore
{
    private const ulong nodesId = GraphLockNamespaces.Nodes;
    private const ulong relationshipsId = GraphLockNamespaces.Relationships;

    // Page owners 0 and 1 hold the catalog and the tree registrations.
    internal const ulong ElementsOwner = 2;
    internal const ulong DefinitionsOwner = 3;

    private static readonly ulong[] _fixedTrees = [nodesId, labelsId, relationshipsId, relationshipTypesId, adjacencyId];

    // False until the statement that creates the trees has succeeded. Its rollback frees their pages
    // before the store forgets the trees, and no reader may follow them in between.
    private volatile bool _hasDirectory;

    // The signed sequence that names every index stays below the fixed trees.
    private static bool IsReserved(ulong id) => id is <= DefinitionsOwner or > long.MaxValue;

    private ulong ReserveIndexId()
    {
        ulong id;
        do { id = (ulong)_storage.ReserveTransactionSequence(); } while (IsReserved(id));
        return id;
    }

    // A location change is part of the statement that moves the element, as its postings are.
    private async ValueTask EnsureTreesAsync(TransactionContext context, CancellationToken token)
    {
        if (Indexes.TryGetIndex(nodesId, treeName, out _)) { return; }
        foreach (ulong id in _fixedTrees)
        { await Indexes.CreateIndexAsync(context, id, new IndexDefinition(treeName), token).ConfigureAwait(false); }
    }

    private ValueTask InsertLocationAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
        => InsertIndexAsync(DirectoryOf(record.Kind), DirectoryKey(record.Id), location, context, token);

    private ValueTask DeleteLocationAsync(GraphRecord record, ulong location, TransactionContext context, CancellationToken token)
        => DeleteIndexEntryAsync(DirectoryOf(record.Kind), DirectoryKey(record.Id), location, context, token);

    private static ulong DirectoryOf(byte kind) => kind == 1 ? nodesId : relationshipsId;

    private static IndexKey DirectoryKey(ulong id)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, id);
        return new IndexKey(bytes);
    }

    private bool TryFindLocation(byte kind, ulong id, TransactionSnapshot snapshot, out ulong location)
    {
        location = 0;
        Span<byte> key = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(key, id);
        return _hasDirectory && Indexes.TryGetIndex(DirectoryOf(kind), treeName, out var index) &&
            index.TryFindVisible(snapshot, key, out location);
    }

    private void EnsureNew(byte kind, ulong id)
    {
        if (TryFindLocation(kind, id, _livePostings, out _)) { throw new ArgumentException(ErrorMessages.IdentityAlreadyExists); }
    }

    private Found? Find(byte kind, ulong id, TransactionSnapshot snapshot, string? property = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (kind == 3) { return FindDefinition(id, snapshot); }
        return TryFindLocation(kind, id, snapshot, out ulong location) ? ReadElement(kind, id, location, snapshot, property) : null;
    }

    // The caller's snapshot pins the version a visible entry names. Without that pin, purge can
    // have given the slot to another element, so the header decides before anything is decoded.
    private Found? ReadElement(byte kind, ulong id, ulong location, TransactionSnapshot snapshot, string? property)
    {
        var (page, slot) = GraphStorage.UnpackLocation(location);
        if (!TryReadHeader(page, slot, ElementsOwner, out var bytes, out byte storedKind, out ulong storedId) ||
            storedKind != kind || storedId != id) { return null; }
        var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
        if (!snapshot.IsVisible(writer) || deleter != TransactionSequence.None && snapshot.IsVisible(deleter)) { return null; }
        var record = DecodeRead(bytes, page, slot, property);
        return new Found(new Reference(page, slot, writer, record.Revision), record);
    }

    private bool TryReadHeader(PageId page, int slot, ulong owner, out ReadOnlyMemory<byte> bytes, out byte kind, out ulong id)
    {
        kind = 0;
        id = 0;
        if (!_storage.TryReadRecord(page, slot, owner, out bytes)) { return false; }
        GraphRecordCodec.EnsureFormat(bytes.Span, page, slot);
        if (bytes.Length < 34) { throw new StorageCorruptionException(page, slot, ErrorMessages.RecordTruncated); }
        kind = GraphRecordCodec.Kind(bytes.Span);
        id = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Span.Slice(18, 8));
        if (kind is < 1 or > 3 || id == 0)
        {
            throw new StorageCorruptionException(page, slot, string.Format(
                System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.RecordHeaderInvalid, kind, id));
        }
        return true;
    }

    // Visits every visible node in identity order. The cursor owns one bounded batch of locations.
    internal IEnumerable<StoredGraphNode> StreamAllNodes(TransactionSnapshot snapshot, CancellationToken token,
        Action? visit, Action<long>? reserve)
    {
        token.ThrowIfCancellationRequested();
        if (!_hasDirectory || !Indexes.TryGetIndex(nodesId, treeName, out var index)) { yield break; }
        reserve?.Invoke(OpeningBytes());
        byte results = 0;
        var cursor = index.OpenCursor(snapshot, IndexKeyRange.All, cancellationToken: token);
        try
        {
            while (cursor.MoveNextAsync(token).GetAwaiter().GetResult())
            {
                token.ThrowIfCancellationRequested();
                ReserveScan(reserve, ref results);
                visit?.Invoke();
                var key = cursor.CurrentKey.Encoded.Span;
                if (key.Length != 8) { throw new StorageCorruptionException(ErrorMessages.DirectoryKeyInvalid); }
                ulong id = BinaryPrimitives.ReadUInt64BigEndian(key);
                if (ReadElement(1, id, cursor.CurrentEntryReference, snapshot, null)?.Record.Node is { } node) { yield return node; }
            }
        }
        finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
    }

    // Every element is reached through the directory, so one element without its trees means a
    // lost registration. The first record also carries the format of a file without a registration.
    private static void EnsureDirectory(GraphStorage storage, bool registered)
    {
        using var elements = storage.GetUnitIterator(ElementsOwner);
        if (!elements.MoveNext()) { return; }
        var first = elements.Current;
        GraphRecordCodec.EnsureFormat(first.Data.Span, first.PageId, first.SlotIndex);
        if (!registered) { throw new StorageCorruptionException(first.PageId, first.SlotIndex, ErrorMessages.DirectoryMissing); }
    }

    private void LoadDefinitions()
    {
        using var records = _storage.GetUnitIterator(DefinitionsOwner);
        while (records.MoveNext())
        {
            var unit = records.Current;
            if (!TryReadHeader(unit.PageId, unit.SlotIndex, DefinitionsOwner, out var bytes, out byte kind, out ulong id)) { continue; }
            var record = GraphRecordCodec.Decode(bytes, unit.PageId, unit.SlotIndex);
            if (kind != 3 || !_definitions.TryAdd(id, new Reference(unit.PageId, unit.SlotIndex,
                RecordVersionStamp.ReadStamps(bytes.Span).Writer, record.Revision)))
            { throw new StorageCorruptionException(unit.PageId, unit.SlotIndex, ErrorMessages.RegistrationIdentityInvalid); }
        }
    }

    private ulong[] DefinitionIds()
    {
        lock (_sync) { return _definitions.Keys.ToArray(); }
    }

    private Found? FindDefinition(ulong id, TransactionSnapshot snapshot)
    {
        lock (_sync)
        {
            if (!_definitions.TryGetValue(id, out var reference)) { return null; }
            if (!TryReadDefinition(reference, id, out var bytes)) { _definitions.Remove(id); return null; }
            var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
            return snapshot.IsVisible(writer) && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter))
                ? new Found(reference, GraphRecordCodec.Decode(bytes, reference.PageId, reference.SlotIndex)) : null;
        }
    }

    // False when purge or undo has removed the record.
    private bool TryReadDefinition(Reference reference, ulong id, out ReadOnlyMemory<byte> bytes)
        => TryReadHeader(reference.PageId, reference.SlotIndex, DefinitionsOwner, out bytes, out _, out ulong stored) &&
            stored == id && RecordVersionStamp.ReadStamps(bytes.Span).Writer == reference.Writer;

    // A posting holds the catalog identity of a label or type but not its name. One live record
    // names every identity it carries, so open reads about one record for each name in use.
    private void LoadTokens()
    {
        lock (_sync)
        {
            _labelTokens.Clear();
            _relationshipTypeTokens.Clear();
        }
        LoadTokens(labelsId);
        LoadTokens(relationshipTypesId);
    }

    private void LoadTokens(ulong indexId)
    {
        if (!Indexes.TryGetIndex(indexId, treeName, out var index)) { return; }
        var named = new HashSet<Guid>();
        IndexKey low = PostingKey(Guid.Empty, 0), high = PostingKey(_maximumTypeId, ulong.MaxValue);
        bool inclusive = true;
        while (TryNameNext(index, new IndexKeyRange(low, high, inclusive, true), named, out Guid token))
        {
            low = PostingKey(token, ulong.MaxValue);
            inclusive = false;
        }
    }

    // Names the first identity of the range and returns it, so that the caller skips its other postings.
    private bool TryNameNext(BTreeIndex index, IndexKeyRange range, HashSet<Guid> named, out Guid token)
    {
        token = default;
        var cursor = index.OpenCursor(_livePostings, range);
        try
        {
            while (cursor.MoveNextAsync().GetAwaiter().GetResult())
            {
                token = new Guid(cursor.CurrentKey.Encoded.Span[..16], bigEndian: true);
                if (named.Contains(token)) { return true; }
                // An unproven writer leaves postings without a record until recovery purges them.
                if (ReadAt(cursor.CurrentEntryReference, _livePostings, property: "") is not { Record: var record }) { continue; }
                lock (_sync)
                {
                    RememberLabels(record);
                    RememberRelationshipType(record);
                }
                if (record.LabelIds is { } labels) { named.UnionWith(labels); } else { named.Add(record.TypeId); }
                if (named.Contains(token)) { return true; }
            }
            return false;
        }
        finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
    }
}
