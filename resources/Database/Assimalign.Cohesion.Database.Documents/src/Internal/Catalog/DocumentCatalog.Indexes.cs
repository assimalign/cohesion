using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentCatalog
{
    // An estimate visits a few leaves at most, whatever the index holds, unless the caller asks for more.
    private const int probeEntries = 512;
    private const int probePages = 32;

    // A longer list is estimated from this many of its values.
    private const int sampledValues = 16;

    // Up to this many values are sought one by one, without a look at the entries between them.
    private const int directSeeks = 64;

    // The engine supplies the spatial operation, as it supplies the text analyzer.
    internal Func<DocumentPlanarOptions, Types.DatabaseCoordinate, ulong>? PlanarCellAt { get; set; }
    internal Func<JsonElement, Action<long>, CancellationToken, HashSet<IndexKey>>? GeoKeys { get; set; }

    internal Action? BeforeIndexRegistrationInsert { get; set; }
    private readonly Dictionary<ulong, (PageId Page, int Slot, long Root)> _registrations = new();
    private readonly Dictionary<ulong, bool> _uniqueIndexes = new();
    private BTreeIndexManager _indexes = null!;
    private PostingIndexManager _postings = null!;
    private HnswIndexManager _graphs = null!;

    /// <summary>
    /// Gets the index leaves that wait for the index-maintenance worker.
    /// </summary>
    internal BTreePruneQueue IndexPruning { get; }

    internal Action<ulong>? IndexBuildStarted { get; set; }
    internal Action<ulong, bool>? IndexBuildStopped { get; set; }
    internal Action<ulong, int>? IndexPagesReclaimed { get; set; }
    internal long IndexBuildMemoryBudget { get; set; } = 256L * 1024 * 1024;

    // Instance-local fault/cancellation seam; each callback observes a completed
    // posting application inside the still-uncommitted physical bracket.
    internal Action<int>? AfterIndexPostingApplied { get; set; }

    // Instance-local work observations for tests of the bounded build.
    internal Action<int>? IndexBuildPostingsBuffered { get; set; }
    internal Action? BeforeIndexKeysRead { get; set; }
    internal Action<string, object, long>? IndexBuildStateCaptured { get; set; }

    /// <summary>
    /// Lists visible index definitions in ordinal name order.
    /// </summary>
    public IReadOnlyList<DocumentIndexMetadata> GetIndexes(Guid collectionId, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return [.. _indexDefinitions.Enumerate(collectionId, snapshot).Select(found => found.Version.Record)];
    }

    /// <summary>
    /// The caller holds the database writer lock through the build and publication.
    /// A definition has 1 to 32 keys (CD03022), at most one DISTINCT array key (CD03025)
    /// and at most 8,092 encoded bytes (CD03026). Scalar index keys fit in 1,024 bytes.
    /// The build charges workspace to the statement memory grant (CD05018).
    /// </summary>
    internal async ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, IReadOnlyList<DocumentIndexKey> keys,
        bool isUnique, bool includeMissing, byte analyzerId, TransactionContext context, CancellationToken cancellationToken,
        ushort dimension = 0, DocumentSimilarity similarity = default, DocumentSpatialIndexOptions? spatial = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(keys);
        EnsureActive(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (keys.Count is < 1 or > 32)
        {
            string message = ErrorMessages.IndexPathCount;
            throw new DatabaseException(message, [new Types.Diagnostic { Code = "CD03022", Message = message, Severity = Types.DiagnosticSeverity.Error }]);
        }
        // Snapshot every caller-owned list before asynchronous work begins.
        var metadata = new DocumentIndexMetadata(collectionId, name, keys, isUnique, includeMissing,
            (ulong)_storage.ReserveTransactionSequence()) { AnalyzerId = analyzerId, Dimension = dimension, Similarity = similarity, Spatial = spatial };
        if (!GetCollections(context.Snapshot).Any(collection => collection.Id == collectionId))
        {
            throw new DocumentCatalogException("CD01002", ErrorMessages.CreateIndexAsyncDocumentCatalog);
        }
        if (_indexDefinitions.Find(collectionId, name, context.Snapshot) is not null)
        {
            throw new DocumentCatalogException("CD03024", string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexAlreadyExists, name));
        }
        var encoded = DocumentCatalogCodec.Encode(new CatalogRecord(null, null, metadata), context.Sequence);
        if (encoded.Length > SlottedPage.MaxRecordSize)
        { throw new DocumentCatalogException("CD03026", ErrorMessages.IndexDefinitionTooLarge); }
        var memory = CreateIndexBudget(cancellationToken);
        memory.Charge(128L + encoded.Length + 8L * metadata.Keys.Count);
        // Validate all existing points at this snapshot before creating any pages.
        // Revisit them in the ordinary bounded build instead of retaining every key.
        if (metadata.Planar.HasValue)
        {
            foreach (var (document, _) in EnumerateDocuments(collectionId, context.Snapshot, cancellationToken: cancellationToken))
            {
                using var check = memory.Reserve();
                check.Charge(128L + document.Name.Length * 2L);
                KeysFor(document, metadata, cancellationToken, check.Charge);
            }
        }
        bool buildSucceeded = false;
        try
        {
            IndexBuildStarted?.Invoke(metadata.ObjectId);
            // Bring the coordinator's idle horizon past the externally reserved
            // owner. The older logical creator still pins it throughout the build;
            // after failure, retirement can progress without another user statement.
            await AdvanceIndexOwnerHorizonAsync(cancellationToken).ConfigureAwait(false);
            ScheduleIndexRetirement(metadata.ObjectId);
            if (dimension != 0)
            {
                ScheduleIndexRetirement(metadata.NullOwner);
                await BuildVectorAsync(metadata, memory, encoded, context, cancellationToken).ConfigureAwait(false);
                buildSucceeded = true;
                return metadata;
            }
            if (analyzerId != 0)
            {
                await BuildFullTextAsync(metadata, memory, encoded, context, cancellationToken).ConfigureAwait(false);
                buildSucceeded = true;
                return metadata;
            }
            var index = await ApplyIndexBuildAsync(context, async bracket =>
            {
                var created = await _indexes.CreateIndexAsync(context, metadata.ObjectId, new IndexDefinition(name), cancellationToken).ConfigureAwait(false);
                _uniqueIndexes[metadata.ObjectId] = metadata.IsUnique;
                SaveRegistrations(bracket);
                return created;
            }, cancellationToken).ConfigureAwait(false);
            AfterIndexRetirementMutation?.Invoke("build-root");
            int applied = 0;
            ExceptionDispatchInfo? invalidKey = null;
            IEnumerable<(RecordVersion<DocumentContentVersion> Version, IndexKey Key)> Entries()
            {
                foreach (var (document, version) in EnumerateDocuments(collectionId, context.Snapshot, cancellationToken: cancellationToken))
                {
                    using var extraction = memory.Reserve();
                    extraction.Charge(128L + document.Name.Length * 2L);
                    HashSet<IndexKey> keys;
                    try { keys = KeysFor(document, metadata, cancellationToken, extraction.Charge); }
                    catch (Exception error) when (isUnique && error is
                        DocumentConstraintViolationException { Path: not null } or DocumentCatalogException { Code: "CD02026" })
                    {
                        // Keep the first key refusal in scan order. The remaining valid
                        // entries can still prove a duplicate before publication.
                        invalidKey ??= ExceptionDispatchInfo.Capture(error);
                        continue;
                    }
                    IndexBuildStateCaptured?.Invoke("keys", keys, extraction.Bytes);
                    IndexBuildPostingsBuffered?.Invoke(keys.Count);
                    foreach (var key in keys) { yield return (version, key); }
                }
            }
            IndexBuildBudget.Reservation? chunkGrant = null;
            // Keep only the largest possible cursor batch, including repeated keys.
            // A single long key must not charge every slot as though it were long.
            PriorityQueue<int, int>? cursorKeyLengths = null;
            if (isUnique)
            {
                memory.Charge(640L);
                cursorKeyLengths = new PriorityQueue<int, int>(64);
            }
            long cursorKeyBytes = 0;
            int maximumKeyLength = 0;
            await IndexBuildLoop.RunAsync(Entries(), async (chunk, token) =>
            {
                AfterIndexRetirementMutation?.Invoke("build-chunk-start");
                IndexBuildStateCaptured?.Invoke("chunk", chunk, chunkGrant!.Bytes);
                await ApplyIndexBuildAsync(context, async bracket =>
                {
                    foreach (var entry in chunk)
                    {
                        await index.InsertVersionAsync(bracket, entry.Key, entry.Version.Location,
                            entry.Version.Writer, TransactionSequence.None, token).ConfigureAwait(false);
                        AfterIndexPostingApplied?.Invoke(++applied);
                    }
                    return true;
                }, token).ConfigureAwait(false);
                AfterIndexRetirementMutation?.Invoke("build-chunk");
            }, async token =>
            {
                (ulong Previous, ulong Current)? conflict = null;
                if (isUnique)
                {
                    // Cursor entries, owned batch keys, continuation, and the
                    // previous key all coexist while the next batch is read.
                    using var cursorGrant = memory.Reserve();
                    cursorGrant.Charge(320L + 64L * 24L + cursorKeyBytes +
                        32L * cursorKeyLengths!.Count + 2L * (32L + maximumKeyLength));
                    // The completed tree supplies key order. Retain just the previous
                    // key, rather than a collection-wide UNIQUE preflight hash set.
                    await using var cursor = index.OpenCursor(context.Snapshot, IndexKeyRange.All, cancellationToken: token);
                    IndexKey? previous = null;
                    ulong previousReference = 0;
                    while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
                    {
                        var key = cursor.CurrentKey;
                        bool unknown = false;
                        for (int component = 0; component < metadata.Keys.Count; component++)
                        {
                            int offset = component == 0 ? 0 : DocumentIndexKeys.OrderPrefix(key, component).Length;
                            if (key.Encoded.Span[offset] is 0 or 1) { unknown = true; break; }
                        }
                        if (!unknown && previous is { } last && last.Equals(key))
                        {
                            conflict = (previousReference, cursor.CurrentEntryReference);
                            break;
                        }
                        previous = unknown ? null : key;
                        previousReference = cursor.CurrentEntryReference;
                    }
                }
                // Release the cursor and its grant before admitting the duplicate's content.
                if (conflict is { } pair)
                {
                    var holder = IndexDocument(metadata, pair.Previous, context.Snapshot);
                    var duplicate = IndexDocument(metadata, pair.Current, context.Snapshot);
                    // Restore ordinal scan order for entries tied by physical reference.
                    if (string.CompareOrdinal(holder.Id, duplicate.Id) > 0) { (holder, duplicate) = (duplicate, holder); }
                    throw Duplicate(metadata, context.Snapshot, holder, duplicate, memory, token);
                }
                invalidKey?.Throw();
                await ApplyAsync(context, bracket =>
                {
                    var inserted = _storage.InsertEntry(bracket, encoded);
                    _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
                    return new ValueTask<(PageId PageId, int SlotIndex)>(inserted);
                }, token, location => Publish(new CatalogRecord(null, null, metadata), location, context.Sequence)).ConfigureAwait(false);
                AfterIndexRetirementMutation?.Invoke("build-published");
            }, cancellationToken, beginChunk: () =>
            {
                chunkGrant = memory.Reserve();
                // The loop allocates one full-capacity array. Reserve a shortened
                // copy's slots per actual entry, before that copy can be allocated.
                try { chunkGrant.Charge(80L + IndexBuildLoop.ChunkSize * 24L); return chunkGrant; }
                catch { chunkGrant.Dispose(); throw; }
            }, retain: entry =>
            {
                chunkGrant!.Charge(24L + 32L + entry.Key.Length);
                if (cursorKeyLengths is not null)
                {
                    int length = entry.Key.Length;
                    maximumKeyLength = Math.Max(maximumKeyLength, length);
                    if (cursorKeyLengths.Count < 64)
                    { cursorKeyLengths.Enqueue(length, length); cursorKeyBytes += length; }
                    else if (length > cursorKeyLengths.Peek())
                    { cursorKeyBytes += length - cursorKeyLengths.DequeueEnqueue(length, length); }
                }
            }).ConfigureAwait(false);
            buildSucceeded = true;
        }
        finally { IndexBuildStopped?.Invoke(metadata.ObjectId, buildSucceeded); }
        return metadata;
    }

    /// <summary>
    /// Tombstones an index definition, retaining its tree for older snapshots.
    /// </summary>
    public async ValueTask DeleteIndexAsync(Guid collectionId, string name, TransactionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(context);
        EnsureActive(context);
        var previous = _indexDefinitions.Find(collectionId, name, context.Snapshot)
            ?? throw new DocumentCatalogException("CD01025", string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexDoesNotExist, name));
        await DeleteAsync(previous, [], context, cancellationToken).ConfigureAwait(false);
        var definition = previous.Record;
        ScheduleIndexRetirement(definition.ObjectId);
        if (definition.Dimension != 0) { ScheduleIndexRetirement(definition.NullOwner); }
    }

    /// <summary>
    /// Seeks an equality prefix and a range on the next component. A null bound leaves that end unrestricted.
    /// Apply the residual predicate to the candidates in ordinal document order using the same snapshot.
    /// </summary>
    /// <remarks>
    /// A list repeats the seek for each of its values and returns a document once, whichever of them find it.
    /// </remarks>
    /// <returns>The documents, or null when the search went beyond its limits.</returns>
    /// <exception cref="ArgumentException">The bounds are not scalar or exceed the index's key count.</exception>
    public async ValueTask<IReadOnlyList<DocumentCatalogEntry>?> SearchIndexAsync(Guid collectionId, string indexName,
        IReadOnlyList<object> equalityPrefix, DocumentIndexList? list, object? lower, bool includeLower, object? upper, bool includeUpper,
        DocumentSearchLimits limits, TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(indexName);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(equalityPrefix);
        var definition = _indexDefinitions.Find(collectionId, indexName, snapshot)?.Record
            ?? throw new DocumentCatalogException("CD01025", string.Format(CultureInfo.CurrentCulture, ErrorMessages.SearchIndexAsyncDocumentCatalog, indexName));
        var index = ResolveIndex(definition);
        var found = new Dictionary<string, DocumentCatalogEntry>(StringComparer.Ordinal);
        long entries = 0;
        long bytes = 0;
        foreach (var range in SeekRanges(index, definition, equalityPrefix, list, lower, includeLower, upper, includeUpper, snapshot, cancellationToken))
        {
            Interlocked.Increment(ref _indexRangesRead);
            await using var cursor = index.OpenCursor(snapshot, range, cancellationToken: cancellationToken);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                if (++entries > limits.Entries) { return null; }
                var (page, slot) = DocumentStorage.UnpackLocation(cursor.CurrentEntryReference);

                // An entry whose catalog record was reclaimed beneath it (a deleted or reverted slot, an
                // owner-zero page freed or reallocated) is stale, as in Find; a page that fails its
                // checksum or cannot be read fails the search (#1342). The identity and stamp checks
                // below reject a slot that now holds another record.
                if (!_storage.TryReadRecord(page, slot, 0, out var record)) { continue; }
                var (writer, deleter) = RecordVersionStamp.ReadStamps(record.Span);
                if (DocumentCatalogCodec.Decode(record.Span, page, slot).Document is not { } document ||
                    document.CollectionId != collectionId || !snapshot.IsVisible(writer) ||
                    deleter != TransactionSequence.None && snapshot.IsVisible(deleter)) { continue; }
                if (limits.Ids?.Contains(document.Id) == false || !found.TryAdd(document.Id, document)) { continue; }
                bytes += document.SearchBytes;
                if (bytes > limits.Bytes) { return null; }
            }
        }
        return found.Values.OrderBy(document => document.Id, StringComparer.Ordinal).ToArray();
    }

    // The key ranges that a search reads: one without a list, and else one for each of its values or
    // one for all of them.
    private static IEnumerable<IndexKeyRange> SeekRanges(BTreeIndex index, DocumentIndexMetadata definition,
        IReadOnlyList<object> equalityPrefix, DocumentIndexList? list, object? lower, bool includeLower, object? upper, bool includeUpper,
        TransactionSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (list is null)
        {
            yield return SeekRange(definition, equalityPrefix, lower, includeLower, upper, includeUpper);
            yield break;
        }
        if (ListSpan(index, definition, equalityPrefix, list, snapshot, cancellationToken) is { } span)
        {
            yield return span;
            yield break;
        }

        // The values are in key order, so one seek after the other visits neighboring leaves.
        var prefix = equalityPrefix.ToList();
        prefix.Insert(list.Position, list.Values[0]);
        foreach (var value in list.Values)
        {
            prefix[list.Position] = value;
            yield return SeekRange(definition, prefix, lower, includeLower, upper, includeUpper);
        }
    }

    // The entries from the first value of a long list to its last one, when they are fewer than its
    // values. One read of them then costs less than the seeks.
    private static IndexKeyRange? ListSpan(BTreeIndex index, DocumentIndexMetadata definition, IReadOnlyList<object> equalityPrefix,
        DocumentIndexList list, TransactionSnapshot snapshot, CancellationToken cancellationToken)
    {
        int values = list.Values.Count;
        if (values <= directSeeks) { return null; }
        var span = SeekRange(definition, equalityPrefix.Take(list.Position).ToArray(), list.Values[0], true, list.Values[^1], true);
        var count = index.CountRange(snapshot, span, entryLimit: values, pageLimit: probePages + values / 32, cancellationToken: cancellationToken);
        return count.IsComplete ? span : null;
    }

    private long _indexRangesCounted;
    private long _indexRangesRead;
    internal long IndexRangesCounted => System.Threading.Interlocked.Read(ref _indexRangesCounted);

    // One for each value of a list that is sought alone, and one for a list that is read as a whole.
    internal long IndexRangesRead => Interlocked.Read(ref _indexRangesRead);

    // Counts physical, snapshot-visible index entries without loading document content.
    // A completed count may still overestimate identities if catalog references are stale.
    internal BTreeRangeCount CountIndexRange(DocumentIndexMetadata definition, IReadOnlyList<object> equalityPrefix,
        object? lower, bool includeLower, object? upper, bool includeUpper, TransactionSnapshot snapshot,
        CancellationToken cancellationToken, int entries = probeEntries)
    {
        System.Threading.Interlocked.Increment(ref _indexRangesCounted);
        return ResolveIndex(definition).CountRange(snapshot,
            SeekRange(definition, equalityPrefix, lower, includeLower, upper, includeUpper),
            entryLimit: entries, pageLimit: Math.Max(probePages, entries / 16), cancellationToken: cancellationToken);
    }

    // Counts what the seeks of a list find. Each value may use the entries that the ones before it left.
    // A longer list is counted from a sample that is spread evenly over its values, with an equal share for
    // each, so its count is never complete.
    internal BTreeRangeCount CountIndexSeeks(DocumentIndexMetadata definition, IReadOnlyList<object> equalityPrefix, DocumentIndexList list,
        object? lower, bool includeLower, object? upper, bool includeUpper, TransactionSnapshot snapshot, out bool sampled,
        CancellationToken cancellationToken, int limit = probeEntries)
    {
        Interlocked.Increment(ref _indexRangesCounted);
        var index = ResolveIndex(definition);
        var prefix = equalityPrefix.ToList();
        prefix.Insert(list.Position, list.Values[0]);
        int probes = Math.Min(sampledValues, list.Values.Count);
        bool all = probes == list.Values.Count;
        long count = 0;
        int entries = 0;
        int pages = 0;
        bool complete = true;
        for (int i = 0; i < probes; i++)
        {
            prefix[list.Position] = list.Values[(int)((long)i * list.Values.Count / probes)];
            int room = all ? limit - entries : limit / probes;
            if (room < 1) { complete = false; break; }

            // The descent alone visits a page on every level of the tree.
            var found = index.CountRange(snapshot, SeekRange(definition, prefix, lower, includeLower, upper, includeUpper),
                entryLimit: room, pageLimit: Math.Max(8, room / 16), cancellationToken: cancellationToken);
            count += found.Count;
            entries += found.EntriesExamined;
            pages += found.PagesVisited;
            complete &= found.IsComplete;
        }
        sampled = !all && complete;
        return all ? new BTreeRangeCount(count, complete, entries, pages) :
            new BTreeRangeCount((count * list.Values.Count + probes - 1) / probes, false, entries, pages);
    }

    // An existence probe over the first varying component's lossy tags, without
    // reading document content. One visible match suffices; an invisible first entry
    // conservatively leaves the domain unproven. No new cross-assembly probe API.
    internal BTreeRangeCount ProbeComplexOrderKeys(DocumentIndexMetadata definition, IReadOnlyList<object> equalityPrefix,
        TransactionSnapshot snapshot, CancellationToken cancellationToken)
    {
        var prefix = DocumentIndexKeys.EncodePrefix(equalityPrefix).Encoded;
        var start = new byte[prefix.Length + 1];
        prefix.Span.CopyTo(start);
        start[^1] = 6;
        var end = (byte[])start.Clone();
        end[^1] = 8;
        return ResolveIndex(definition).CountRange(snapshot, new IndexKeyRange(new IndexKey(start), new IndexKey(end), true, false),
            entryLimit: 1, pageLimit: 32, cancellationToken: cancellationToken);
    }

    private static IndexKeyRange SeekRange(DocumentIndexMetadata definition, IReadOnlyList<object> equalityPrefix,
        object? lower, bool includeLower, object? upper, bool includeUpper)
    {
        if (equalityPrefix.Count > definition.Keys.Count ||
            equalityPrefix.Count == definition.Keys.Count && (lower is not null || upper is not null))
        { throw new ArgumentException(ErrorMessages.SeekBoundsTooWide, nameof(equalityPrefix)); }
        var prefix = DocumentIndexKeys.EncodePrefix(equalityPrefix);
        IndexKey? start = equalityPrefix.Count == 0 ? null : prefix;
        IndexKey? end = equalityPrefix.Count == 0 ? null : DocumentIndexKeys.Successor(prefix);
        if (lower is not null)
        {
            var key = DocumentIndexKeys.EncodePrefix(equalityPrefix, lower);
            start = includeLower ? key : DocumentIndexKeys.Successor(key);
        }
        if (upper is not null)
        {
            var key = DocumentIndexKeys.EncodePrefix(equalityPrefix, upper);
            end = includeUpper ? DocumentIndexKeys.Successor(key) : key;
        }
        // A direct catalog search can name a spatial tree with no upper
        // bound. Keep that range below the two nearest-only prefixes too.
        if (end is null && definition.Spatial is not null) { end = DocumentSpatialKeys.MissingRange.Start; }
        return new IndexKeyRange(start, end, true, false);
    }

    /// <summary>
    /// Removes abandoned writers from B+Trees, including spatial, full-text and vector indexes before
    /// recovery checkpointing.
    /// </summary>
    public async ValueTask RecoverIndexesAsync(IReadOnlySet<TransactionSequence> writers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writers);
        using var bracket = _storage.BeginTransaction();
        await _indexes.PurgeWritersAsync(bracket, writers, cancellationToken).ConfigureAwait(false);
        SaveRegistrations(bracket);
        bracket.Commit();
    }

    // What each index of the collection has to do when a document replaces the prior one. Either of
    // them can be missing. Without a prior document the prior location is zero.
    private List<IndexChange> PrepareIndexChanges(Guid collectionId, string documentId, DocumentImage? current, DocumentCatalogEntry? prior,
        ulong priorLocation, TransactionSnapshot snapshot, CancellationToken cancellationToken, long remainingMemory)
    {
        var changes = new List<IndexChange>();
        bool buildsStructures = false;
        foreach (var definition in _indexDefinitions.Enumerate(collectionId, snapshot))
        {
            var metadata = definition.Version.Record;
            changes.Add(new IndexChange(metadata, null, null, priorLocation, false));
            buildsStructures |= metadata.Dimension != 0 || metadata.Spatial is not null;
        }
        if (changes.Count == 0)
        {
            current?.Dispose();
            return changes;
        }

        // Vectors and cells have a limit in every write. The images alone have the one of their statement, and
        // nobody counts what a short one takes.
        long longest = Math.Max(current?.Length ?? 0, prior?.Length ?? 0);
        var memory = !buildsStructures && !DocumentImage.MayExceed(longest, remainingMemory) ? null
            : new IndexBuildBudget(buildsStructures ? Math.Min(remainingMemory, IndexBuildMemoryBudget) : remainingMemory,
                cancellationToken, static limit => new DocumentCatalogException("CD05018",
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.AggregateMemoryExceeded, limit)));

        // One parse of an image serves all indexes. The images follow each other, so a write holds one parsed
        // document at a time. The new one comes first: an index that refuses it needs nothing of the old one.
        long workspace = 0;
        if (current is not null)
        {
            using var image = current;
            using var held = memory?.Reserve();
            Action<long>? reserve = held is null ? null : held.Charge;
            foreach (ref var change in CollectionsMarshal.AsSpan(changes))
            {
                if (memory is not null) { ChargeChange(memory, change.Metadata, ref workspace); }
                var entries = ReadEntries(image, documentId, change.Metadata, out bool distinct, reserve, memory, cancellationToken);
                change = change with { After = entries, CheckUnique = change.Metadata.IsUnique && !distinct };
            }
        }
        if (prior is { } stored)
        {
            using var image = OpenImage(stored);
            using var held = memory?.Reserve();
            Action<long>? reserve = held is null ? null : held.Charge;
            foreach (ref var change in CollectionsMarshal.AsSpan(changes))
            {
                if (memory is not null && current is null) { ChargeChange(memory, change.Metadata, ref workspace); }
                change = change with { Before = ReadEntries(image, documentId, change.Metadata, out _, reserve, memory, cancellationToken) };
            }
        }
        return changes;
    }

    // What both images leave to a vector or spatial index, and its undo receipts, stay until the entries are
    // applied. One vector is inserted at a time, so the indexes share the largest workspace.
    private static void ChargeChange(IndexBuildBudget memory, DocumentIndexMetadata metadata, ref long workspace)
    {
        if (metadata.Spatial is not null)
        {
            memory.Charge(metadata.IsGeo ? 2048L * DocumentSpatialIndexOptions.GeoCoveringLimit : 2048L);
        }
        else if (metadata.Dimension != 0)
        {
            long required = VectorWorkspace(metadata.Dimension);
            memory.Charge(Math.Max(0, required - workspace) + 1024L + metadata.Dimension * 8L);
            workspace = Math.Max(workspace, required);
        }
    }

    // The content behind an entry. Its user disposes it.
    internal DocumentImage OpenImage(DocumentCatalogEntry document)
        => new(_storage, new DocumentContentReference(document.HeadLocation, document.Length, document.Checksum));

    // What an image contributes to an index: a vector or that it has none, the terms of its text, or keys.
    // The reservation pays for the image and lasts as long as it does.
    private object ReadEntries(DocumentImage image, string documentId, DocumentIndexMetadata metadata, out bool distinct,
        Action<long>? reserve, IndexBuildBudget? memory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        distinct = false;
        if (metadata.Dimension != 0)
        {
            using var extraction = memory!.Reserve();
            return ReadVector(image, metadata, reserve, extraction.Charge, cancellationToken);
        }
        if (metadata.AnalyzerId != 0) { return ReadText(image, metadata, reserve, null, cancellationToken); }
        if (metadata.Spatial is null) { return ReadKeys(image, documentId, metadata, out distinct, reserve, null, cancellationToken); }

        HashSet<IndexKey> keys;
        using (var extraction = memory!.Reserve())
        {
            keys = ReadKeys(image, documentId, metadata, out _, reserve, extraction.Charge, cancellationToken);
        }

        // The fixed allowance of a cell covers a key of eight bytes. A longer key keeps the id of its
        // document, and so does its undo copy.
        foreach (var key in keys)
        {
            if (key.Length > sizeof(ulong)) { memory.Charge(2L * (key.Length - sizeof(ulong))); }
        }
        return keys;
    }

    // The keys of a document that an index build reads.
    private HashSet<IndexKey> KeysFor(DocumentCatalogEntry document, DocumentIndexMetadata metadata, CancellationToken cancellationToken,
        Action<long> reserve)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var image = OpenImage(document);
        BeforeIndexKeysRead?.Invoke();
        return ReadKeys(image, document.Id, metadata, out _, reserve, reserve, cancellationToken);
    }

    // The first reservation pays for the image, the second one for what the keys need.
    private HashSet<IndexKey> ReadKeys(DocumentImage image, string documentId, DocumentIndexMetadata metadata, out bool distinct,
        Action<long>? reserveImage, Action<long>? reserve, CancellationToken cancellationToken)
    {
        try
        {
            return DocumentIndexKeys.Read(image.Read(reserveImage, cancellationToken), metadata, out distinct, cancellationToken, reserve,
                cellAt: PlanarCellAt, geoKeys: GeoKeys, documentId: documentId);
        }
        catch (Exception error) when (error is JsonException or FormatException)
        {
            throw DocumentStorage.InvalidContent(error.Message);
        }
    }

    private IndexBuildBudget CreateIndexBudget(CancellationToken cancellationToken)
        => new(IndexBuildMemoryBudget, cancellationToken, limit =>
            new DocumentCatalogException("CD05018", string.Format(CultureInfo.CurrentCulture, ErrorMessages.AggregateMemoryExceeded, limit)));

    private DocumentCatalogEntry IndexDocument(DocumentIndexMetadata metadata, ulong reference, TransactionSnapshot snapshot)
        => PostingDocument(metadata.CollectionId, reference, snapshot)
            ?? throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid);

    private DocumentConstraintViolationException Duplicate(DocumentIndexMetadata metadata, TransactionSnapshot snapshot,
        DocumentCatalogEntry holder, DocumentCatalogEntry duplicate, IndexBuildBudget memory, CancellationToken cancellationToken)
    {
        // The metadata lookup also supplied the immutable content reference. Read only
        // the duplicate's chain, under the same bounds as build key extraction.
        using var grant = memory.Reserve();
        grant.Charge(32L + duplicate.Length);
        var reference = new DocumentContentReference(duplicate.HeadLocation, duplicate.Length, duplicate.Checksum);
        var content = _storage.ReadContent(reference);
        string values = DocumentUniqueKeyFormatter.Values(content, metadata.Paths, grant.Charge, cancellationToken);
        return DocumentConstraintViolationException.Duplicate(metadata.Name,
            GetCollections(snapshot).First(collection => collection.Id == metadata.CollectionId).Name,
            string.Join(", ", metadata.Paths), values, holder.Id, duplicate.Id);
    }

    private async ValueTask CheckUniqueAsync(List<IndexChange> changes, DocumentCatalogEntry document,
        TransactionContext context, CancellationToken cancellationToken)
    {
        TransactionSnapshot? latest = null;
        foreach (var change in changes)
        {
            if (!change.CheckUnique || change.NewKeys.Count == 0) { continue; }
            var key = change.NewKeys.Single(); // UNIQUE definitions cannot contain an array key.
            // Commit marks the context Committed before releasing the writer lock,
            // but coordinator untracking follows release. Such a writer is already visible.
            latest ??= new TransactionSnapshot(context.Sequence, TransactionSequence.None,
                new TransactionSequence(ulong.MaxValue), _coordinator.GetOpenContexts().Where(item => item.State != TransactionState.Committed).Select(item => item.Sequence));
            await using var cursor = ResolveIndex(change.Metadata).OpenCursor(latest, new IndexKeyRange(key, key, true, true), cancellationToken: cancellationToken);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                if (cursor.CurrentEntryReference != change.OldLocation)
                {
                    var holder = IndexDocument(change.Metadata, cursor.CurrentEntryReference, latest);
                    throw Duplicate(change.Metadata, latest, holder, document, CreateIndexBudget(cancellationToken), cancellationToken);
                }
            }
        }
    }

    private async ValueTask ApplyIndexChangesAsync(List<IndexChange> changes, (PageId PageId, int SlotIndex) inserted,
        TransactionContext context, CancellationToken cancellationToken)
    {
        int applied = 0;
        foreach (var change in changes)
        {
            if (change.Metadata.Dimension != 0)
            {
                if (change.Before is not null)
                {
                    await ApplyVectorChangeAsync(change.Metadata, change.Before, change.OldLocation, false, context, cancellationToken).ConfigureAwait(false);
                    AfterIndexPostingApplied?.Invoke(++applied);
                }
                if (change.After is not null)
                {
                    await ApplyVectorChangeAsync(change.Metadata, change.After, DocumentStorage.PackLocation(inserted.PageId, inserted.SlotIndex),
                        true, context, cancellationToken).ConfigureAwait(false);
                    AfterIndexPostingApplied?.Invoke(++applied);
                }
                continue;
            }
            if (change.Metadata.AnalyzerId != 0)
            {
                var postings = ResolvePostings(change.Metadata);
                if (change.Before is DocumentText old)
                {
                    var removal = await postings.DeleteAsync(context, change.OldLocation, old.Terms, cancellationToken).ConfigureAwait(false);
                    removal.Record(_coordinator.VersionStore);
                    AfterIndexPostingApplied?.Invoke(++applied);
                }
                if (change.After is DocumentText current)
                {
                    var addition = await postings.InsertAsync(context, DocumentStorage.PackLocation(inserted.PageId, inserted.SlotIndex),
                        current.Length, current.Terms, cancellationToken).ConfigureAwait(false);
                    addition.Record(_coordinator.VersionStore);
                    AfterIndexPostingApplied?.Invoke(++applied);
                }
                continue;
            }
            var index = ResolveIndex(change.Metadata);
            var undo = new IndexUndo(this, change.Metadata);
            foreach (var oldKey in change.OldKeys)
            {
                await index.DeleteAsync(context, oldKey, change.OldLocation, cancellationToken).ConfigureAwait(false);
                _coordinator.VersionStore.RecordIndexEntryTombstoned(context.Sequence, undo, oldKey.Encoded, change.OldLocation);
                AfterIndexPostingApplied?.Invoke(++applied);
            }
            foreach (var newKey in change.NewKeys)
            {
                ulong location = DocumentStorage.PackLocation(inserted.PageId, inserted.SlotIndex);
                await index.InsertAsync(context, newKey, location, cancellationToken).ConfigureAwait(false);
                _coordinator.VersionStore.RecordIndexEntryCreated(context.Sequence, undo, newKey.Encoded, location);
                AfterIndexPostingApplied?.Invoke(++applied);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal BTreeIndex ResolveIndex(DocumentIndexMetadata metadata)
        => _indexes.TryGetIndex(metadata.ObjectId, metadata.Name, out var index)
            ? index : throw new DocumentCatalogException("CD06105", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CatalogResolveIndexDocumentCatalog, metadata.Name));

    private async ValueTask<T> ApplyAsync<T>(TransactionContext context,
        Func<StorageTransaction, ValueTask<T>> apply, CancellationToken cancellationToken, Action<T>? committed)
    {
        // Lock/latch order: caller's database writer lock -> coordinator apply
        // gate -> index latch -> storage page latch. The lock of a directory is
        // held for its own step alone, and nothing else is taken under it.
        // Cursors release their index latch before we read catalog/content pages.
        try
        {
            return await _coordinator.ApplyStatementAsync(context, apply, durable: false, cancellationToken, committed).ConfigureAwait(false);
        }
        catch
        {
            // Physical rollback restores pages; reattach the manager's in-memory roots
            // from those restored registrations before logical undo or another write.
            OpenIndexes();
            throw;
        }
    }

    private async ValueTask<T> ApplyIndexBuildAsync<T>(TransactionContext context,
        Func<StorageTransaction, ValueTask<T>> apply, CancellationToken cancellationToken, Action<T>? committed = null)
    {
        try { return await _coordinator.ApplyStatementAsync(context, apply, durable: true, cancellationToken, committed).ConfigureAwait(false); }
        catch { OpenIndexes(); throw; }
    }

    private async ValueTask AdvanceIndexOwnerHorizonAsync(CancellationToken cancellationToken)
    {
        var fence = await _coordinator.BeginSnapshotPinAsync(cancellationToken).ConfigureAwait(false);
        await _coordinator.RollbackAsync(fence, CancellationToken.None).ConfigureAwait(false);
    }

    internal async ValueTask<long> PruneIndexesAsync(TransactionSequence bound, CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? failure = null;
        long pruned = 0;
        Retirement.StartRound();
        try { ReclaimIndexes(bound, cancellationToken); }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure = ExceptionDispatchInfo.Capture(error); }
        try { pruned = await _indexes.PruneAsync(bound, cancellationToken).ConfigureAwait(false); }
        catch (Exception error) when (error is not (ObjectDisposedException or OperationCanceledException or OutOfMemoryException)
            && !cancellationToken.IsCancellationRequested)
        { failure ??= ExceptionDispatchInfo.Capture(error); }
        failure?.Throw();
        return pruned;
    }

    private void OpenIndexes(bool scheduleReclamation = true)
    {
        lock (_indexRegistrySync)
        {
            _registrations.Clear();
            _uniqueIndexes.Clear();
            var registrations = new List<BTreeIndexRegistration>();
            var postings = new List<PostingIndexRegistration>();
            var graphs = new List<HnswIndexRegistration>();
            foreach (var (registration, page, slot, isUnique) in ReadRegistrations(_storage))
            {
                if (registration.RootPageId < 0 && IndexRetirementStatus(registration.ObjectId, _coordinator.PruneBound, true) == 0)
                { throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid); }
                if (registration.RootPageId > 0)
                {
                    if (registration.Definition.Kind == IndexKind.Posting) { postings.Add(PostingRegistration(registration)); }
                    else if (registration.Definition.Kind == IndexKind.Hnsw) { graphs.Add(GraphRegistration(registration)); }
                    else { registrations.Add(registration); }
                }
                _uniqueIndexes.Add(registration.ObjectId, isUnique);
                _registrations.Add(registration.ObjectId, (page, slot, registration.RootPageId));
                if (scheduleReclamation && (registration.RootPageId < 0 ||
                    IndexRetirementStatus(registration.ObjectId, _coordinator.PruneBound, false) != 0))
                { ScheduleIndexRetirement(registration.ObjectId); }
            }
            PostingIndexManager.EnsureFormat(_storage, postings);
            HnswIndexManager.EnsureFormat(_storage, graphs);
            _indexes = BTreeIndexManager.Create(new BTreeIndexManagerOptions
            {
                Storage = _storage,
                TransactionSource = ResolveStatementBracket,
                PruneBound = () => _coordinator.PruneBound,
                PruneQueue = IndexPruning,
                ExistingIndexes = registrations
            });
            _postings = PostingIndexManager.Create(_indexes, postings);
            _graphs = HnswIndexManager.Create(_indexes, graphs);
        }
    }

    private static List<(BTreeIndexRegistration Registration, PageId Page, int Slot, bool IsUnique)> ReadRegistrations(DocumentStorage storage)
    {
        var registrations = new List<(BTreeIndexRegistration, PageId, int, bool)>();
        var objectIds = new HashSet<ulong>();
        using var iterator = storage.GetUnitIterator(1);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            BTreeIndexRegistration registration;
            bool isUnique;
            try
            {
                using var stream = new MemoryStream(unit.Data.ToArray(), writable: false);
                using var reader = new BinaryReader(stream, new UTF8Encoding(false, true));
                if (reader.ReadUInt64() != 0 || reader.ReadUInt64() != 0 || reader.ReadByte() != 5)
                {
                    throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationHeaderInvalid);
                }
                DocumentCatalogCodec.EnsureVersion(5, reader.ReadByte());
                ulong objectId = reader.ReadUInt64();
                long root = reader.ReadInt64();
                string name = DocumentCatalogCodec.ReadString(reader) ?? throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationNameMissing);
                byte flags = reader.ReadByte();
                if (flags > 3 || objectId <= 1 || objectId == DocumentStorage.ContentOwner || root == 0 || root == long.MinValue || stream.Position != stream.Length || !objectIds.Add(objectId))
                {
                    throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid);
                }
                registration = new BTreeIndexRegistration(objectId, new IndexDefinition(name,
                    flags switch { 3 => IndexKind.Hnsw, 2 => IndexKind.Posting, _ => IndexKind.BTree }), root);
                isUnique = flags == 1;
            }
            catch (Exception error) when (error is DocumentCatalogException or IOException or ArgumentException or OverflowException)
            {
                var malformed = error as DocumentCatalogException
                    ?? new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationMalformed, error);
                throw DocumentCatalogCodec.At(unit.PageId, unit.SlotIndex, malformed);
            }
            // A device failure reading the root says nothing about the registration bytes.
            if (registration.RootPageId > 0)
            {
                using var page = storage.PageManager.GetPage((PageId)registration.RootPageId);
                if (page.Page.OwnerId != registration.ObjectId)
                {
                    throw DocumentCatalogCodec.At(unit.PageId, unit.SlotIndex,
                        new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid));
                }
            }
            registrations.Add((registration, unit.PageId, unit.SlotIndex, isUnique));
        }
        return registrations;
    }

    private static byte[] RegistrationBytes(ulong owner, long root, string name, byte flags)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(0UL);
        writer.Write(0UL);
        writer.Write((byte)5);
        writer.Write(DocumentCatalogCodec.IndexRecordVersion);
        writer.Write(owner);
        writer.Write(root);
        DocumentCatalogCodec.WriteString(writer, name);
        writer.Write(flags);
        return stream.ToArray();
    }

    private void SaveRegistrations(StorageTransaction bracket)
    {
        foreach (var registration in _indexes.ExportRegistrations())
        {
            if (_registrations.TryGetValue(registration.ObjectId, out var prior) && prior.Root == registration.RootPageId)
            {
                continue;
            }
            var bytes = RegistrationBytes(registration.ObjectId, registration.RootPageId, registration.Definition.Name,
                (byte)(_uniqueIndexes.GetValueOrDefault(registration.ObjectId) ? 1 : 0));
            if (_registrations.ContainsKey(registration.ObjectId))
            {
                _storage.UpdateEntry(bracket, prior.Page, prior.Slot, bytes);
                _registrations[registration.ObjectId] = (prior.Page, prior.Slot, registration.RootPageId);
            }
            else
            {
                BeforeIndexRegistrationInsert?.Invoke();
                var location = _storage.InsertIndexRegistration(bracket, bytes);
                _registrations[registration.ObjectId] = (location.PageId, location.SlotIndex, registration.RootPageId);
                ScheduleIndexRetirement(registration.ObjectId);
            }
        }
    }

    private static readonly HashSet<IndexKey> _noKeys = [];

    // A tree carries key sets. A posting index carries complete analyzed documents,
    // including a length marker even for a document with no terms. A vector
    // change carries the narrowed point or the companion tree marker.
    private readonly record struct IndexChange(DocumentIndexMetadata Metadata, object? Before,
        object? After, ulong OldLocation, bool CheckUnique)
    {
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal HashSet<IndexKey> OldKeys => (HashSet<IndexKey>?)Before ?? _noKeys;

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal HashSet<IndexKey> NewKeys => (HashSet<IndexKey>?)After ?? _noKeys;
    }

    // The index manager's storage transaction for a context: the shared statement bracket the
    // coordinator owns, or this catalog's own error when there is none.
    private StorageTransaction ResolveStatementBracket(TransactionContext context)
        => _coordinator.TryGetStorageTransaction(context, out var bracket)
            ? bracket : throw new InvalidOperationException(ErrorMessages.CatalogResolveStatementBracketFailure);

    [global::System.Diagnostics.DebuggerDisplay("IndexUndo")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalog.IndexUndo.DebugView))]
    private sealed class IndexUndo : RecordVersionIndex
    {
        private readonly DocumentCatalog _catalog;
        private readonly DocumentIndexMetadata _metadata;

        /// <summary>
        /// Undo resolves the current physical tree from the catalog when it runs.
        /// </summary>
        public IndexUndo(DocumentCatalog catalog, DocumentIndexMetadata metadata)
        {
            _catalog = catalog;
            _metadata = metadata;
        }

        public override bool Equals(object? obj) => obj is IndexUndo other && ReferenceEquals(_catalog, other._catalog) && _metadata.ObjectId == other._metadata.ObjectId;
        public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_catalog), _metadata.ObjectId);

        private BTreeIndex Tree => _metadata.Dimension == 0 ? _catalog.ResolveIndex(_metadata) : _catalog.ResolveNulls(_metadata);

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
            TransactionSequence writer, CancellationToken cancellationToken)
            => Tree.EraseAsync(transaction, new IndexKey(key), entryReference, writer, cancellationToken);

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
            TransactionSequence writer, CancellationToken cancellationToken)
            => Tree.ClearDeleterAsync(transaction, new IndexKey(key), entryReference, writer, cancellationToken);

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalog.IndexUndo value)
            {
                _ = value;
            }
        }
    }
}
