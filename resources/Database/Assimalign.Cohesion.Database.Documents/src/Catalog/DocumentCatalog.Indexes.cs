using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Documents.Storage;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog;

public sealed partial class DocumentCatalog
{
    // The engine supplies the spatial operation, as it supplies the text analyzer.
    internal Func<DocumentPlanarOptions, Types.DatabaseCoordinate, ulong>? PlanarCellAt { get; set; }
    internal Func<JsonElement, Action<long>, CancellationToken, HashSet<IndexKey>>? GeoKeys { get; set; }

    internal Action? BeforeIndexRegistrationInsert { get; set; }
    private readonly Dictionary<(Guid CollectionId, string Name), Versions> _indexDefinitions = new();
    private readonly Dictionary<ulong, (PageId Page, int Slot, long Root)> _registrations = new();
    private readonly Dictionary<ulong, bool> _uniqueIndexes = new();
    private BTreeIndexManager _indexes = null!;
    private PostingIndexManager _postings = null!;
    private HnswIndexManager _graphs = null!;
    internal Action<ulong>? IndexBuildStarted { get; set; }
    internal Action<ulong, bool>? IndexBuildStopped { get; set; }
    internal Action<ulong, int>? IndexPagesReclaimed { get; set; }
    internal long IndexBuildMemoryBudget { get; set; } = 256L * 1024 * 1024;

    // Instance-local fault/cancellation seam; each callback observes a completed
    // posting application inside the still-uncommitted physical bracket.
    internal Action<int>? AfterIndexPostingApplied { get; set; }

    // Instance-local work observations for bounded build staging and lock-order tests.
    internal Action<int>? IndexBuildPostingsBuffered { get; set; }
    internal Action<bool>? BeforeIndexKeysRead { get; set; }
    internal Action<string, object, long>? IndexBuildStateCaptured { get; set; }

    /// <summary>Lists visible index definitions in ordinal name order.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="snapshot">The visibility snapshot.</param>
    /// <returns>The visible definitions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">A persisted catalog record is malformed.</exception>
    public IReadOnlyList<DocumentIndexMetadata> GetIndexes(Guid collectionId, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            var result = new List<DocumentIndexMetadata>();
            foreach (var key in _indexDefinitions.Keys.Where(key => key.CollectionId == collectionId)
                .OrderBy(key => key.Name, StringComparer.Ordinal).ToArray())
            {
                if (FindIndex(key.CollectionId, key.Name, snapshot) is { } found)
                {
                    result.Add(found.Record.Index!.Value);
                }
            }
            return result;
        }
    }

    /// <summary>Builds a nonunique B+Tree and publishes its definition in the supplied transaction.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="name">The new index name.</param>
    /// <param name="path">The document field path.</param>
    /// <param name="context">The active transaction; the caller holds the database writer lock.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The new index definition.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is null or white space, or <paramref name="path"/> is not a document field path.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="DocumentCatalogException">
    /// The collection is absent, the index already exists, an existing document's indexed scalar
    /// encodes beyond the index key limit, the encoded definition exceeds 8,092 bytes (CD03026), or
    /// build workspace exceeds the configured statement memory budget (CD05018).
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the build applied.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended, or its end began, before the build was applied.</exception>
    public async ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, string path,
        TransactionContext context, CancellationToken cancellationToken = default)
        => await CreateIndexAsync(collectionId, name, [path], false, context, cancellationToken).ConfigureAwait(false);

    /// <summary>Builds a composite index and checks valued scalar uniqueness before publication.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="name">The new ordinal index name.</param>
    /// <param name="paths">One to 32 ordered document paths.</param>
    /// <param name="isUnique">Whether keys containing only valued scalars must be unique.</param>
    /// <param name="context">The active transaction; the caller holds the database writer lock.</param>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>The published index definition.</returns>
    /// <exception cref="ArgumentNullException">The paths or context are null.</exception>
    /// <exception cref="ArgumentException">A name or path is invalid.</exception>
    /// <exception cref="DatabaseException">The path count is zero or exceeds 32 (CD03022).</exception>
    /// <exception cref="DocumentCatalogException">The collection is absent, the name exists, a key exceeds 1024 bytes,
    /// the encoded definition exceeds 8,092 bytes (CD03026), or build workspace exceeds
    /// the configured statement memory budget (CD05018).</exception>
    /// <exception cref="DocumentConstraintViolationException">A UNIQUE key is duplicate or non-scalar.</exception>
    /// <exception cref="InvalidOperationException">The context is not active.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended before publication.</exception>
    /// <exception cref="OperationCanceledException">The build was canceled.</exception>
    public async ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, IReadOnlyList<string> paths,
        bool isUnique, TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return await CreateIndexAsync(collectionId, name, paths.Select(DocumentIndexKey.Scalar).ToArray(),
            isUnique, false, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Builds a typed index with DISTINCT array postings and optional leading MISSING inclusion.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="name">The ordinal index name.</param>
    /// <param name="keys">One to 32 keys, containing at most one DISTINCT array projection.</param>
    /// <param name="isUnique">Whether scalar keys are unique; must be false for array indexes.</param>
    /// <param name="includeMissing">Whether to index a MISSING leading scalar key; must be false for a leading array key.</param>
    /// <param name="context">The active transaction; the caller holds the database writer lock.</param>
    /// <param name="cancellationToken">Cancels extraction or physical application.</param>
    /// <returns>The new index definition.</returns>
    /// <exception cref="ArgumentNullException">The keys, a key, or context are null.</exception>
    /// <exception cref="ArgumentException">The name is invalid.</exception>
    /// <exception cref="DatabaseException">The key count is outside 1..32 (CD03022).</exception>
    /// <exception cref="DocumentCatalogException">The array definition is unsupported (CD03025), a key exceeds
    /// 1024 bytes, the encoded definition exceeds 8,092 bytes (CD03026), the collection is absent, the name exists,
    /// or build workspace exceeds the configured statement memory budget (CD05018).</exception>
    /// <exception cref="DocumentConstraintViolationException">A UNIQUE key is duplicate or non-scalar.</exception>
    /// <exception cref="InvalidOperationException">The context is not active.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended before publication.</exception>
    /// <exception cref="OperationCanceledException">The build was canceled.</exception>
    public async ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, IReadOnlyList<DocumentIndexKey> keys,
        bool isUnique, bool includeMissing, TransactionContext context, CancellationToken cancellationToken = default)
        => await CreateIndexAsync(collectionId, name, keys, isUnique, includeMissing, 0, context, cancellationToken).ConfigureAwait(false);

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
        lock (_sync)
        {
            if (FindIndex(collectionId, name, context.Snapshot) is not null)
            {
                throw new DocumentCatalogException("CD03024", string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexAlreadyExists, name));
            }
        }
        var encoded = DocumentCatalogCodec.Encode(new CatalogRecord(null, null, metadata), context.Sequence);
        if (encoded.Length > SlottedPage.MaxRecordSize)
        { throw new DocumentCatalogException("CD03026", ErrorMessages.IndexDefinitionTooLarge); }
        var memory = CreateIndexBudget(cancellationToken);
        memory.Charge(128L + encoded.Length + 8L * metadata.Keys.Count);
        string[] names;
        lock (_sync)
        {
            // The catalog owns the strings. Snapshot references, with an exact-size
            // array, without decoding or retaining the collection's document versions.
            int count = _documents.Keys.Count(key => key.CollectionId == collectionId);
            memory.Charge(24L + 8L * count);
            names = new string[count];
            int position = 0;
            foreach (var key in _documents.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (key.CollectionId != collectionId) { continue; }
                names[position++] = key.Name;
            }
        }
        Array.Sort(names, StringComparer.Ordinal);
        IndexBuildStateCaptured?.Invoke("names", names, 24L + 8L * names.Length);
        // Validate all existing points at this snapshot before creating any pages.
        // Revisit them in the ordinary bounded build instead of retaining every key.
        if (metadata.Planar.HasValue)
        {
            foreach (string id in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var check = memory.Reserve();
                check.Charge(128L + id.Length * 2L);
                if (FindDocument(collectionId, id, context.Snapshot) is { } entry)
                { KeysFor(entry, metadata, out _, cancellationToken, check.Charge); }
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
                await BuildVectorAsync(metadata, names, memory, encoded, context, cancellationToken).ConfigureAwait(false);
                buildSucceeded = true;
                return metadata;
            }
            if (analyzerId != 0)
            {
                await BuildFullTextAsync(metadata, names, memory, encoded, context, cancellationToken).ConfigureAwait(false);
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
            IEnumerable<(Reference Reference, IndexKey Key)> Entries()
            {
                const int documentChunkSize = 16;
                for (int first = 0; first < names.Length; first += documentChunkSize)
                {
                    using var documentsGrant = memory.Reserve();
                    int count = Math.Min(documentChunkSize, names.Length - first);
                    documentsGrant.Charge(24L + 64L * count);
                    var documents = new (DocumentCatalogEntry Document, Reference? Reference)[count];
                    // Resolve visible versions once per source chunk. Extraction and all
                    // physical apply/admission waits happen after releasing the monitor.
                    lock (_sync)
                    {
                        for (int offset = 0; offset < count; offset++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string documentName = names[first + offset];
                            documentsGrant.Charge(32L + documentName.Length * 2L);
                            if (FindDocumentVersion(collectionId, documentName, context.Snapshot) is { } found)
                            { documents[offset] = (found.Record.Document!.Value, found.Reference); }
                        }
                    }
                    IndexBuildStateCaptured?.Invoke("documents", documents, documentsGrant.Bytes);
                    foreach (var (document, reference) in documents)
                    {
                        if (reference is null) { continue; }
                        using var extraction = memory.Reserve();
                        HashSet<IndexKey> keys;
                        try { keys = KeysFor(document, metadata, out _, cancellationToken, extraction.Charge); }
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
                        foreach (var key in keys) { yield return (reference, key); }
                    }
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
                        await index.InsertVersionAsync(bracket, entry.Key,
                            DocumentStorage.PackLocation(entry.Reference.PageId, entry.Reference.SlotIndex),
                            entry.Reference.Writer, TransactionSequence.None, token).ConfigureAwait(false);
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
                var location = await ApplyAsync(context, bracket =>
                {
                    var inserted = _storage.InsertEntry(bracket, encoded);
                    _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
                    return new ValueTask<(PageId PageId, int SlotIndex)>(inserted);
                }, token).ConfigureAwait(false);
                lock (_sync)
                {
                    Add(new CatalogRecord(null, null, metadata), new Reference(location.PageId, location.SlotIndex, context.Sequence));
                }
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

    /// <summary>Tombstones an index definition, retaining its tree for older snapshots.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="name">The index name.</param>
    /// <param name="context">The active transaction.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task representing the operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="context"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">The index does not exist in the transaction's snapshot.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the physical application.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended, or its end began, before the mutation was applied.</exception>
    public async ValueTask DeleteIndexAsync(Guid collectionId, string name, TransactionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(context);
        Found? previous;
        lock (_sync)
        {
            previous = FindIndex(collectionId, name, context.Snapshot);
        }
        if (previous is null)
        {
            throw new DocumentCatalogException("CD01025", string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexDoesNotExist, name));
        }
        await DeleteAsync(previous, context, cancellationToken).ConfigureAwait(false);
        var definition = previous.Value.Record.Index!.Value;
        ScheduleIndexRetirement(definition.ObjectId);
        if (definition.Dimension != 0) { ScheduleIndexRetirement(definition.NullOwner); }
    }

    /// <summary>Seeks a scalar key range and returns visible documents in ordinal identity order.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="indexName">The visible index name.</param>
    /// <param name="lower">The inclusive or exclusive scalar lower bound, or null for unbounded.</param>
    /// <param name="includeLower">Whether the lower bound is included.</param>
    /// <param name="upper">The scalar upper bound, or null for unbounded.</param>
    /// <param name="includeUpper">Whether the upper bound is included.</param>
    /// <param name="snapshot">The visibility snapshot shared with the residual predicate.</param>
    /// <param name="cancellationToken">Cancels iteration.</param>
    /// <returns>The matching visible metadata.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="indexName"/> or <paramref name="snapshot"/> is null.</exception>
    /// <exception cref="ArgumentException">A bound is not a scalar an index key can encode.</exception>
    /// <exception cref="DocumentCatalogException">
    /// The index is not visible in <paramref name="snapshot"/>, its physical tree is missing, or a
    /// persisted catalog record is malformed.
    /// </exception>
    /// <exception cref="StorageCorruptionException">A matching entry's catalog page failed its checksum or is malformed.</exception>
    /// <exception cref="StorageIOException">A matching entry's catalog page could not be read.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled during the iteration.</exception>
    public async ValueTask<IReadOnlyList<DocumentCatalogEntry>> SearchIndexAsync(Guid collectionId, string indexName,
        object? lower, bool includeLower, object? upper, bool includeUpper, TransactionSnapshot snapshot,
        CancellationToken cancellationToken = default)
        => await SearchIndexAsync(collectionId, indexName, [], lower, includeLower, upper, includeUpper,
            snapshot, cancellationToken).ConfigureAwait(false);

    /// <summary>Seeks a leading equality prefix and a range on the next key component.</summary>
    /// <param name="collectionId">The collection identity.</param>
    /// <param name="indexName">The visible index name.</param>
    /// <param name="equalityPrefix">Ordered scalar values for leading paths.</param>
    /// <param name="lower">The next component's lower bound, or null.</param>
    /// <param name="includeLower">Whether the lower bound is inclusive.</param>
    /// <param name="upper">The next component's upper bound, or null.</param>
    /// <param name="includeUpper">Whether the upper bound is inclusive.</param>
    /// <param name="snapshot">The visibility snapshot.</param>
    /// <param name="cancellationToken">Cancels iteration.</param>
    /// <returns>Visible candidate documents in ordinal identity order; apply the residual predicate.</returns>
    /// <exception cref="ArgumentNullException">The name, prefix or snapshot is null.</exception>
    /// <exception cref="ArgumentException">The bounds are not scalar or exceed the index's key count.</exception>
    /// <exception cref="DocumentCatalogException">The definition or tree is absent or malformed.</exception>
    /// <exception cref="StorageCorruptionException">A matching entry's catalog page failed its checksum or is malformed.</exception>
    /// <exception cref="StorageIOException">A matching entry's catalog page could not be read.</exception>
    /// <exception cref="OperationCanceledException">Iteration was canceled.</exception>
    public async ValueTask<IReadOnlyList<DocumentCatalogEntry>> SearchIndexAsync(Guid collectionId, string indexName,
        IReadOnlyList<object> equalityPrefix, object? lower, bool includeLower, object? upper, bool includeUpper,
        TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(indexName);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(equalityPrefix);
        DocumentIndexMetadata definition;
        lock (_sync)
        {
            definition = FindIndex(collectionId, indexName, snapshot)?.Record.Index
                ?? throw new DocumentCatalogException("CD01025", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SearchIndexAsyncDocumentCatalog, indexName));
        }
        var index = ResolveIndex(definition);
        var range = SeekRange(definition, equalityPrefix, lower, includeLower, upper, includeUpper);
        var result = new Dictionary<string, DocumentCatalogEntry>(StringComparer.Ordinal);
        await using var cursor = index.OpenCursor(snapshot, range, cancellationToken: cancellationToken);
        while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
        {
            var (page, slot) = DocumentStorage.UnpackLocation(cursor.CurrentEntryReference);

            // An entry whose catalog record was reclaimed beneath it (a deleted or reverted slot, an
            // owner-zero page freed or reallocated) is stale, as in Find; a page that fails its
            // checksum or cannot be read fails the search (#1342). The identity and stamp checks
            // below reject a slot that now holds another record.
            if (!_storage.TryReadRecord(page, slot, 0, out var bytes))
            {
                continue;
            }

            var record = DocumentCatalogCodec.Decode(bytes.Span, page, slot);
            var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
            if (record.Document is { } document && document.CollectionId == collectionId
                && snapshot.IsVisible(writer) && (deleter == TransactionSequence.None || !snapshot.IsVisible(deleter)))
            {
                result[document.Id] = document;
            }
        }
        return result.Values.OrderBy(document => document.Id, StringComparer.Ordinal).ToArray();
    }

    private long _indexRangesCounted;
    internal long IndexRangesCounted => System.Threading.Interlocked.Read(ref _indexRangesCounted);

    // Counts physical, snapshot-visible index entries without loading document content.
    // A completed count may still overestimate identities if catalog references are stale.
    internal BTreeRangeCount CountIndexRange(DocumentIndexMetadata definition, IReadOnlyList<object> equalityPrefix,
        object? lower, bool includeLower, object? upper, bool includeUpper, TransactionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        System.Threading.Interlocked.Increment(ref _indexRangesCounted);
        return ResolveIndex(definition).CountRange(snapshot,
            SeekRange(definition, equalityPrefix, lower, includeLower, upper, includeUpper),
            entryLimit: 512, pageLimit: 32, cancellationToken: cancellationToken);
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
    /// Removes abandoned writers from B+Trees, including spatial, full-text and vector indexes before recovery checkpointing.
    /// </summary>
    /// <param name="writers">The uncommitted writers identified by shared recovery.</param>
    /// <param name="cancellationToken">Cancels the scrub.</param>
    /// <returns>A task representing the scrub.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="writers"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled; the scrub's storage bracket is rolled back.</exception>
    public async ValueTask RecoverIndexesAsync(IReadOnlySet<TransactionSequence> writers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writers);
        using var bracket = _storage.BeginTransaction();
        await _indexes.PurgeWritersAsync(bracket, writers, cancellationToken).ConfigureAwait(false);
        SaveRegistrations(bracket);
        bracket.Commit();
    }

    private Found? FindIndex(Guid collectionId, string name, TransactionSnapshot snapshot)
    {
        if (!_indexDefinitions.TryGetValue((collectionId, name), out var versions)) { return null; }
        var found = Find(versions, snapshot, record => record.Index is { } index && index.CollectionId == collectionId && index.Name == name);
        if (versions.Count == 0) { Retire(versions); }
        return found;
    }

    private List<IndexChange> PrepareIndexChanges(DocumentCatalogEntry? document, Found? previous, TransactionSnapshot snapshot,
        CancellationToken cancellationToken, long remainingMemory)
    {
        var priorDocument = previous?.Record.Document;
        if (document is null && priorDocument is null)
        {
            return [];
        }
        var collectionId = document?.CollectionId ?? priorDocument!.Value.CollectionId;
        var result = new List<IndexChange>();
        IndexBuildBudget? maintenance = null;
        long workspace = 0;
        foreach (var metadata in GetIndexes(collectionId, snapshot))
        {
            if (metadata.Dimension != 0 || metadata.Spatial is not null)
            {
                maintenance ??= new IndexBuildBudget(Math.Min(remainingMemory, IndexBuildMemoryBudget),
                    cancellationToken, static limit => new DocumentCatalogException("CD05018",
                        string.Format(CultureInfo.CurrentCulture, ErrorMessages.AggregateMemoryExceeded, limit)));
                if (metadata.Spatial is not null)
                {
                    // Hold both key sets and undo receipts until application. The
                    // content and DOM lease is released between extractions.
                    maintenance.Charge(metadata.IsGeo ? 2048L * DocumentSpatialIndexOptions.GeoCoveringLimit : 2048L);
                    result.Add(new IndexChange(metadata,
                        SpatialKeys(priorDocument, metadata, maintenance, cancellationToken),
                        SpatialKeys(document, metadata, maintenance, cancellationToken),
                        previous is { } item ? DocumentStorage.PackLocation(item.Reference.PageId, item.Reference.SlotIndex) : 0,
                        false));
                    continue;
                }
                long required = VectorWorkspace(metadata.Dimension);
                if (required > workspace)
                {
                    maintenance.Charge(required - workspace);
                    workspace = required;
                }
                result.Add(PrepareVectorChange(metadata, previous, document, maintenance, cancellationToken));
                continue;
            }
            if (metadata.AnalyzerId != 0)
            {
                result.Add(new IndexChange(metadata,
                    priorDocument is { } before ? ReadText(before, metadata, cancellationToken) : null,
                    document is { } after ? ReadText(after, metadata, cancellationToken) : null,
                    previous is { } original ? DocumentStorage.PackLocation(original.Reference.PageId, original.Reference.SlotIndex) : 0,
                    false));
                continue;
            }
            bool distinct = true;
            var newKeys = document is { } current ? KeysFor(current, metadata, out distinct, cancellationToken) : [];
            result.Add(new IndexChange(metadata,
                priorDocument is { } old ? KeysFor(old, metadata, out _, cancellationToken) : new HashSet<IndexKey>(), newKeys,
                previous is { } prior ? DocumentStorage.PackLocation(prior.Reference.PageId, prior.Reference.SlotIndex) : 0,
                metadata.IsUnique && !distinct));
        }
        return result;
    }

    private HashSet<IndexKey> SpatialKeys(DocumentCatalogEntry? document, DocumentIndexMetadata metadata,
        IndexBuildBudget memory, CancellationToken token)
    {
        if (document is not { } entry) { return []; }
        using var extraction = memory.Reserve();
        var keys = KeysFor(entry, metadata, out _, token, extraction.Charge);
        // The fixed per-cell allowance covers eight-byte keys. Keep the
        // variable identity suffix and its undo copy admitted after extraction.
        foreach (var key in keys)
        {
            if (key.Length > sizeof(ulong)) { memory.Charge(2L * (key.Length - sizeof(ulong))); }
        }
        return keys;
    }

    private HashSet<IndexKey> KeysFor(DocumentCatalogEntry document, DocumentIndexMetadata metadata, out bool distinct,
        CancellationToken cancellationToken, Action<long>? reserve = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        reserve?.Invoke(32L + document.Length);
        BeforeIndexKeysRead?.Invoke(Monitor.IsEntered(_sync));
        var reference = new DocumentContentReference(document.HeadLocation, document.Length, document.Checksum);
        try
        {
            return DocumentIndexKeys.Read(reserve is null ? _storage.ReadContent(reference) : _storage.ReadContentForTraversal(reference),
                metadata, out distinct, cancellationToken, reserve, cellAt: PlanarCellAt, geoKeys: GeoKeys, documentId: document.Id);
        }
        catch (Exception error) when (error is System.Text.Json.JsonException or FormatException)
        {
            throw new StorageCorruptionException(string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.DocumentStorageReadContentFailure2, error.Message));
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
        var content = _storage.ReadContentForTraversal(reference);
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
        Func<StorageTransaction, ValueTask<T>> apply, CancellationToken cancellationToken)
    {
        // Lock/latch order: caller's database writer lock -> coordinator apply
        // gate -> index latch -> storage page latch. Key preparation may take
        // the catalog monitor before storage latches, but never spans an await.
        // No catalog monitor is held while entering apply, undo or index cursors;
        // cursors release their index latch before we read catalog/content pages.
        try
        {
            return await _coordinator.ApplyStatementAsync(context, apply, durable: false, cancellationToken: cancellationToken).ConfigureAwait(false);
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
        Func<StorageTransaction, ValueTask<T>> apply, CancellationToken cancellationToken)
    {
        try { return await _coordinator.ApplyStatementAsync(context, apply, durable: true, cancellationToken: cancellationToken).ConfigureAwait(false); }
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

    // A tree carries key sets. A posting index carries complete analyzed documents,
    // including a length marker even for a document with no terms. A vector
    // change carries the narrowed point or the companion tree marker.
    private readonly record struct IndexChange(DocumentIndexMetadata Metadata, object? Before,
        object? After, ulong OldLocation, bool CheckUnique)
    {
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal HashSet<IndexKey> OldKeys => (HashSet<IndexKey>)Before!;

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal HashSet<IndexKey> NewKeys => (HashSet<IndexKey>)After!;
    }

    // The index manager's storage transaction for a context: the shared statement bracket the
    // coordinator owns, or this catalog's own error when there is none.
    private StorageTransaction ResolveStatementBracket(TransactionContext context)
        => _coordinator.TryGetStorageTransaction(context, out var bracket)
            ? bracket : throw new InvalidOperationException(ErrorMessages.CatalogResolveStatementBracketFailure);

    [global::System.Diagnostics.DebuggerDisplay("IndexUndo")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Catalog.DocumentCatalog.IndexUndo.DebugView))]
    private sealed class IndexUndo : RecordVersionIndex
    {
        private readonly DocumentCatalog _catalog;
        private readonly DocumentIndexMetadata _metadata;

        /// <summary>
        /// Initializes a new instance of the <see cref="IndexUndo"/> class.
        /// </summary>
        /// <param name="catalog">The catalog that resolves the index's physical tree when an undo runs.</param>
        /// <param name="metadata">The metadata of the index whose entries are undone.</param>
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
            public DebugView(global::Assimalign.Cohesion.Database.Documents.Catalog.DocumentCatalog.IndexUndo value)
            {
                _ = value;
            }
        }
    }
}
