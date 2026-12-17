using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Storage;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Catalog;

/// <summary>The snapshot-visible collection and document metadata of one logical database.</summary>
/// <remarks>
/// <para>
/// Mutations join the supplied logical transaction and do not commit it. The caller
/// acquires model locks and resolves write conflicts before invoking a mutation.
/// Listing uses the metadata directory and never traverses document content.
/// </para>
/// <para>
/// <b>Shape (concrete-types plan, phase 4, #1260).</b> One sealed type with a private
/// constructor behind <see cref="Open"/>: it replaces the former <c>IDocumentCatalog</c>
/// interface, the <c>DocumentCatalog</c> static factory and their internal implementation (the
/// triplet of <c>database-area.md</c> rule 1).
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentCatalog")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Catalog.DocumentCatalog.DebugView))]
public sealed partial class DocumentCatalog
{
    private readonly DocumentStorage _storage;
    private readonly TransactionCoordinator _coordinator;
    private readonly object _sync = new();
    private long _recordReadCount;
    private readonly LinkedList<Versions> _maintenance = new();
    private LinkedListNode<Versions>? _maintenanceCursor;

    private readonly Dictionary<string, Versions> _collections = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid CollectionId, string Name), Versions> _documents = new();

    // Deterministic lookup-work observability for this assembly's tests.
    internal long RecordReadCount { get { lock (_sync) { return _recordReadCount; } } }
    internal int CachedReferenceCount { get { lock (_sync) { return _collections.Values.Concat(_documents.Values).Concat(_indexDefinitions.Values).Sum(versions => versions.Count); } } }

    private DocumentCatalog(DocumentStorage storage, TransactionCoordinator coordinator)
    {
        _storage = storage;
        _coordinator = coordinator;
    }

    /// <summary>Loads recovered metadata and durably detaches abandoned index registrations or inserts orphan receipts before admitting operations.</summary>
    /// <param name="storage">The same storage that holds chunk records.</param>
    /// <param name="coordinator">The coordinator bound to that storage and its record space.</param>
    /// <returns>The database's metadata catalog.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="DocumentCatalogException">Persisted catalog metadata is malformed or unsupported.</exception>
    /// <exception cref="IndexFormatException">A tree, full-text, vector, planar or geospatial index uses an unsupported page format.</exception>
    /// <exception cref="StorageCorruptionException">A registration or unknown index-owner page fails integrity verification.</exception>
    public static DocumentCatalog Open(DocumentStorage storage, TransactionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(coordinator);
        var catalog = new DocumentCatalog(storage, coordinator);
        // Owner zero is exclusively metadata; opening never materializes chunks.
        using var iterator = storage.GetUnitIterator(0);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            var record = DocumentCatalogCodec.Decode(unit.Data.Span, unit.PageId, unit.SlotIndex);
            var (writer, deleter) = RecordVersionStamp.ReadStamps(unit.Data.Span);
            catalog.Add(record, new Reference(unit.PageId, unit.SlotIndex, writer), deleter);
        }
        foreach (var versions in catalog._maintenance) { versions.RebuildPublicationOrder(); }
        catalog.OpenIndexes();
        catalog.CollectAbandonedIndexOwners();
        storage.UndoScopesChanged = catalog.UndoScopesChanged;
        storage.CreatedVersionUndone = catalog.CreatedVersionUndone;
        return catalog;
    }

    private HashSet<TransactionSequence>? _markedWriters;

    private void UndoScopesChanged(TransactionSequence writer, bool active)
    {
        lock (_sync)
        {
            if (active) { (_markedWriters ??= new()).Add(writer); }
            else { _markedWriters?.Remove(writer); }
        }
    }

    private void CreatedVersionUndone(PageId page, int slot, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Span[16] is not (1 or 2 or 4)) { return; }
        var record = DocumentCatalogCodec.Decode(bytes.Span, page, slot);
        var writer = RecordVersionStamp.ReadStamps(bytes.Span).Writer;
        lock (_sync)
        {
            Versions? versions;
            if (record.Collection is { } collection) { _collections.TryGetValue(collection.Name, out versions); }
            else if (record.Index is { } index) { _indexDefinitions.TryGetValue((index.CollectionId, index.Name), out versions); }
            else { var document = record.Document!.Value; _documents.TryGetValue((document.CollectionId, document.Name), out versions); }
            if (versions is null) { return; }
            versions.RemoveLocation(page, slot, writer);
            if (versions.Count == 0) { Retire(versions); }
        }
    }

    /// <summary>
    /// Checks catalog headers, index registrations and the formats of live B+Trees,
    /// full-text, vector, planar and geospatial indexes. The engine calls this before recovery writes any pages.
    /// <see cref="Open"/> checks again as it attaches the indexes. Registration records
    /// carry no MVCC stamps, so they read the same before and after the recovery scrub.
    /// </summary>
    /// <param name="storage">The storage that holds the index registrations and trees.</param>
    /// <exception cref="ArgumentNullException"><paramref name="storage"/> is null.</exception>
    /// <exception cref="IndexFormatException">A tree, full-text, vector, planar or geospatial index uses an unsupported page format.</exception>
    /// <exception cref="DocumentCatalogException">A metadata header or index registration is malformed or unsupported.</exception>
    public static void EnsureIndexFormat(DocumentStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        var registrations = ReadRegistrations(storage);
        var retiring = registrations.Where(entry => entry.Registration.RootPageId < 0)
            .Select(entry => entry.Registration.ObjectId).ToHashSet();
        var aborted = retiring.Count == 0 ? null : TransactionRecovery.Analyze(storage.WriteAheadJournal, storage.CheckpointActiveTransactions).Aborted;
        using (var iterator = storage.GetUnitIterator(0))
        {
            while (iterator.MoveNext())
            {
                var unit = iterator.Current;
                DocumentCatalogCodec.EnsureHeader(unit.Data.Span, unit.PageId, unit.SlotIndex);
                if (retiring.Count != 0 && unit.Data.Span[16] == 4)
                {
                    var record = DocumentCatalogCodec.Decode(unit.Data.Span, unit.PageId, unit.SlotIndex);
                    var (writer, deleter) = RecordVersionStamp.ReadStamps(unit.Data.Span);
                    var index = record.Index!.Value;
                    if ((retiring.Contains(index.ObjectId) || index.Dimension != 0 && retiring.Contains(index.NullOwner)) &&
                        !aborted!.Contains(writer) &&
                        (deleter == TransactionSequence.None || aborted.Contains(deleter)))
                    { throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid); }
                }
            }
        }
        var live = registrations.Where(entry => entry.Registration.RootPageId > 0).Select(entry => entry.Registration);
        BTreeIndexManager.EnsureFormat(storage, live.Where(item => item.Definition.Kind == IndexKind.BTree));
        PostingIndexManager.EnsureFormat(storage, live.Where(item => item.Definition.Kind == IndexKind.Posting).Select(PostingRegistration));
        HnswIndexManager.EnsureFormat(storage, live.Where(item => item.Definition.Kind == IndexKind.Hnsw).Select(GraphRegistration));
    }

    /// <summary>Finds a collection visible through a snapshot.</summary>
    /// <param name="name">The case-sensitive collection name.</param>
    /// <param name="snapshot">The reader's visibility snapshot.</param>
    /// <returns>The visible collection, or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="snapshot"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">A persisted catalog record is malformed.</exception>
    public DocumentCollectionMetadata? FindCollection(string name, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            return FindCollectionVersion(name, snapshot)?.Record.Collection;
        }
    }

    /// <summary>Lists collections visible through a snapshot, ordered by ordinal name.</summary>
    /// <param name="snapshot">The reader's visibility snapshot.</param>
    /// <returns>The visible collection metadata.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">A persisted catalog record is malformed.</exception>
    public IReadOnlyList<DocumentCollectionMetadata> GetCollections(TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            var result = new List<DocumentCollectionMetadata>();
            foreach (string name in _collections.Keys.Order(StringComparer.Ordinal).ToArray())
            {
                if (FindCollectionVersion(name, snapshot) is { } found)
                {
                    result.Add(found.Record.Collection!.Value);
                }
            }
            return result;
        }
    }

    /// <summary>Creates or replaces a collection metadata version in the supplied transaction.</summary>
    /// <param name="collection">The complete collection metadata.</param>
    /// <param name="context">The logical transaction owning the mutation.</param>
    /// <param name="cancellationToken">Cancels the operation before physical application.</param>
    /// <returns>A task representing the operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The collection identity or name is invalid, or a schema-owned collection names no owning schema.
    /// </exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the physical application.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended, or its end began, before the mutation was applied.</exception>
    public async ValueTask SaveCollectionAsync(DocumentCollectionMetadata collection, TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection.Name);
        if (collection.Id == Guid.Empty)
        {
            throw new ArgumentException(ErrorMessages.CatalogSaveCollectionAsyncArgument, nameof(collection));
        }
        if (collection.Owner is not (DatabaseObjectOwner.Adhoc or DatabaseObjectOwner.Schema)
            || (collection.Owner == DatabaseObjectOwner.Schema && string.IsNullOrWhiteSpace(collection.OwningSchema)))
        {
            throw new ArgumentException(ErrorMessages.CatalogSaveCollectionAsyncArgument2, nameof(collection));
        }

        Found? previous;
        lock (_sync)
        {
            previous = FindCollectionVersion(collection.Name, context.Snapshot);
        }
        await SaveAsync(new CatalogRecord(collection, null), previous, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Tombstones a collection metadata version in the supplied transaction.</summary>
    /// <param name="collectionId">The stable collection identity.</param>
    /// <param name="context">The logical transaction owning the mutation.</param>
    /// <param name="cancellationToken">Cancels the operation before physical application.</param>
    /// <returns>A task representing the operation.</returns>
    /// <remarks>The caller handles ownership enforcement and deletion of contained documents.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the physical application.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended, or its end began, before the mutation was applied.</exception>
    public async ValueTask DeleteCollectionAsync(Guid collectionId, TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        Found? previous = null;
        lock (_sync)
        {
            foreach (string name in _collections.Keys.ToArray())
            {
                var found = FindCollectionVersion(name, context.Snapshot);
                if (found?.Record.Collection?.Id == collectionId)
                {
                    previous = found;
                    break;
                }
            }
        }
        await DeleteAsync(previous, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds a document metadata version visible through a snapshot.</summary>
    /// <param name="collectionId">The stable collection identity.</param>
    /// <param name="name">The case-sensitive document name.</param>
    /// <param name="snapshot">The reader's visibility snapshot.</param>
    /// <returns>The visible document metadata, or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="snapshot"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">A persisted catalog record is malformed.</exception>
    public DocumentCatalogEntry? FindDocument(Guid collectionId, string name, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            return FindDocumentVersion(collectionId, name, snapshot)?.Record.Document;
        }
    }

    /// <summary>Lists visible document metadata, optionally filtered by an ordinal name prefix.</summary>
    /// <param name="collectionId">The stable collection identity.</param>
    /// <param name="prefix">The case-sensitive name prefix, or null for all names.</param>
    /// <param name="snapshot">The reader's visibility snapshot.</param>
    /// <returns>The visible document metadata ordered by ordinal name.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">A persisted catalog record is malformed.</exception>
    public IReadOnlyList<DocumentCatalogEntry> GetDocuments(Guid collectionId, string? prefix, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            var result = new List<DocumentCatalogEntry>();
            foreach (var key in _documents.Keys
                .Where(key => key.CollectionId == collectionId && (prefix is null || key.Name.StartsWith(prefix, StringComparison.Ordinal)))
                .OrderBy(key => key.Name, StringComparer.Ordinal).ToArray())
            {
                if (FindDocumentVersion(collectionId, key.Name, snapshot) is { } found)
                {
                    result.Add(found.Record.Document!.Value);
                }
            }
            return result;
        }
    }

    internal (DocumentCatalogEntry[] Entries, bool Complete) GetDocumentSample(Guid collectionId, TransactionSnapshot snapshot,
        int limit, Action<long> reserve, CancellationToken cancellationToken)
    {
        // The directory is unordered. Keep only the first visible identities in scan order.
        // Once one excess identity is visible, later larger identities need no version lookup.
        reserve(384);
        var first = new PriorityQueue<DocumentCatalogEntry, string>(
            Comparer<string>.Create(static (left, right) => string.CompareOrdinal(right, left)));
        bool complete = true;
        int lookupNameLength = 0;
        lock (_sync)
        {
            foreach (var key in _documents.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (key.CollectionId != collectionId ||
                    !complete && string.CompareOrdinal(key.Name, first.Peek().Id) > 0) { continue; }

                if (key.Name.Length > lookupNameLength)
                {
                    reserve(4L * (key.Name.Length - lookupNameLength));
                    lookupNameLength = key.Name.Length;
                }
                if (FindDocumentVersion(collectionId, key.Name, snapshot)?.Record.Document is not { } visible) { continue; }
                var entry = visible with { Id = key.Name };
                if (first.Count < limit)
                {
                    // Account for the live and growing heap arrays before Enqueue can allocate.
                    reserve(320);
                    first.Enqueue(entry, key.Name);
                }
                else
                {
                    complete = false;
                    first.EnqueueDequeue(entry, key.Name);
                }
            }
        }

        reserve(24L + 64L * first.Count);
        var entries = new DocumentCatalogEntry[first.Count];
        for (int i = entries.Length - 1; i >= 0; i--) { entries[i] = first.Dequeue(); }
        return (entries, complete);
    }

    internal string[] GetCollectionNamesForSampling(Action<long> reserve)
    {
        string[] names;
        lock (_sync)
        {
            // Names are borrowed from the directory. Visibility is resolved when
            // each name is visited, through the same pinned statement snapshot.
            reserve(96L + 8L * _collections.Count);
            names = new string[_collections.Count];
            _collections.Keys.CopyTo(names, 0);
        }
        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

    /// <summary>Creates or replaces document metadata in the supplied transaction.</summary>
    /// <param name="document">The complete document metadata and chunk head reference.</param>
    /// <param name="context">The logical transaction owning the mutation.</param>
    /// <param name="cancellationToken">Cancels the operation before physical application.</param>
    /// <returns>A task representing the operation.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="ArgumentException">The document identity, name, or length is invalid.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="DocumentCatalogException">An indexed scalar, full-text term or text vector exceeds
    /// its index limit, the required analyzer is unavailable, a point falls outside the planar extent (CD02032),
    /// or vector or spatial maintenance exceeds the statement grant (CD05018).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the physical application.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended, or its end began, before the mutation was applied.</exception>
    public ValueTask SaveDocumentAsync(DocumentCatalogEntry document, TransactionContext context, CancellationToken cancellationToken = default)
        => SaveDocumentAsync(document, context, cancellationToken, long.MaxValue);

    internal async ValueTask SaveDocumentAsync(DocumentCatalogEntry document, TransactionContext context, CancellationToken cancellationToken,
        long remainingMemory)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(document.Name);
        if (document.CollectionId == Guid.Empty || document.Length <= 0 || document.Length > int.MaxValue || document.HeadLocation == 0 || document.Version == 0)
        {
            throw new ArgumentException(ErrorMessages.CatalogSaveDocumentAsyncArgument, nameof(document));
        }

        Found? previous;
        lock (_sync)
        {
            previous = FindDocumentVersion(document.CollectionId, document.Name, context.Snapshot);
        }
        await SaveAsync(new CatalogRecord(null, document), previous, context, cancellationToken, remainingMemory).ConfigureAwait(false);
    }

    /// <summary>Tombstones document metadata in the supplied transaction.</summary>
    /// <param name="collectionId">The stable collection identity.</param>
    /// <param name="name">The case-sensitive document name.</param>
    /// <param name="context">The logical transaction owning the mutation.</param>
    /// <param name="cancellationToken">Cancels the operation before physical application.</param>
    /// <returns>A task representing the operation.</returns>
    /// <remarks>The caller tombstones the content chain in the same logical transaction.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="context"/> is null.</exception>
    /// <exception cref="DocumentCatalogException">The catalog cannot extract the existing document's index keys or full-text terms,
    /// or vector or spatial maintenance exceeds the statement grant (CD05018).</exception>
    /// <exception cref="InvalidOperationException"><paramref name="context"/> is not active.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled before the physical application.</exception>
    /// <exception cref="TransactionAbortedException">The transaction ended, or its end began, before the mutation was applied.</exception>
    public ValueTask DeleteDocumentAsync(Guid collectionId, string name, TransactionContext context, CancellationToken cancellationToken = default)
        => DeleteDocumentAsync(collectionId, name, context, cancellationToken, long.MaxValue);

    internal async ValueTask DeleteDocumentAsync(Guid collectionId, string name, TransactionContext context, CancellationToken cancellationToken,
        long remainingMemory)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(context);
        Found? previous;
        lock (_sync)
        {
            previous = FindDocumentVersion(collectionId, name, context.Snapshot);
        }
        await DeleteAsync(previous, context, cancellationToken, remainingMemory).ConfigureAwait(false);
    }

    private async ValueTask SaveAsync(CatalogRecord record, Found? previous, TransactionContext context, CancellationToken cancellationToken,
        long remainingMemory = long.MaxValue)
    {
        EnsureActive(context);
        byte[] bytes = DocumentCatalogCodec.Encode(record, context.Sequence);
        var changes = PrepareIndexChanges(record.Document, previous, context.Snapshot, cancellationToken, remainingMemory);
        if (record.Document is { } document) { await CheckUniqueAsync(changes, document, context, cancellationToken).ConfigureAwait(false); }
        var location = await ApplyAsync(context, async bracket =>
        {
            if (previous is { } old)
            {
                Tombstone(bracket, old.Reference, context.Sequence);
            }
            var inserted = _storage.InsertEntry(bracket, bytes);
            _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
            await ApplyIndexChangesAsync(changes, inserted, context, cancellationToken).ConfigureAwait(false);
            SaveRegistrations(bracket);
            return inserted;
        }, cancellationToken).ConfigureAwait(false);

        // Publish only after the physical bracket succeeds. Readers re-read stamps
        // so transaction rollback, purge and page reuse cannot stale the directory.
        lock (_sync)
        {
            Add(record, new Reference(location.PageId, location.SlotIndex, context.Sequence));
        }
    }

    private async ValueTask DeleteAsync(Found? previous, TransactionContext context, CancellationToken cancellationToken,
        long remainingMemory = long.MaxValue)
    {
        EnsureActive(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (previous is not { } old)
        {
            return;
        }
        var changes = PrepareIndexChanges(null, previous, context.Snapshot, cancellationToken, remainingMemory);
        await ApplyAsync(context, async bracket =>
        {
            Tombstone(bracket, old.Reference, context.Sequence);
            await ApplyIndexChangesAsync(changes, default, context, cancellationToken).ConfigureAwait(false);
            SaveRegistrations(bracket);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    private void Tombstone(StorageTransaction bracket, Reference reference, TransactionSequence writer)
    {
        var bytes = _storage.ReadEntry(reference.PageId, reference.SlotIndex);
        var tombstoned = RecordVersionStamp.WithDeleter(bytes.Span, writer);
        _storage.UpdateEntry(bracket, reference.PageId, reference.SlotIndex, tombstoned);
        _coordinator.VersionStore.RecordTombstoned(writer, reference.PageId, reference.SlotIndex);
    }

    private void Add(CatalogRecord record, Reference reference, TransactionSequence? recoveredDeleter = null)
    {
        Versions? versions;
        if (record.Collection is { } collection)
        {
            if (!_collections.TryGetValue(collection.Name, out versions))
            {
                _collections[collection.Name] = versions = new Versions();
                Track(versions, value => value.Collection?.Name == collection.Name, () => _collections.Remove(collection.Name));
            }
        }
        else if (record.Index is { } index)
        {
            var key = (index.CollectionId, index.Name);
            if (!_indexDefinitions.TryGetValue(key, out versions))
            {
                _indexDefinitions[key] = versions = new Versions();
                Track(versions, value => value.Index is { } index && index.CollectionId == key.CollectionId && index.Name == key.Name, () => _indexDefinitions.Remove(key));
            }
            _indexOwners[index.ObjectId] = versions;
            if (index.Dimension != 0) { _indexOwners[index.NullOwner] = versions; }
        }
        else
        {
            var document = record.Document!.Value;
            var key = (document.CollectionId, document.Name);
            if (!_documents.TryGetValue(key, out versions))
            {
                _documents[key] = versions = new Versions();
                Track(versions, value => value.Document is { } document && document.CollectionId == key.CollectionId && document.Name == key.Name, () => _documents.Remove(key));
            }
        }
        versions.Add(reference, recoveredDeleter, _markedWriters?.Contains(reference.Writer) == true);
    }

    private Found? FindCollectionVersion(string name, TransactionSnapshot snapshot)
    {
        if (!_collections.TryGetValue(name, out var versions))
        {
            return null;
        }
        var result = Find(versions, snapshot, record => record.Collection?.Name == name);
        if (versions.Count == 0)
        {
            Retire(versions);
        }
        return result;
    }

    private Found? FindDocumentVersion(Guid collectionId, string name, TransactionSnapshot snapshot)
    {
        if (!_documents.TryGetValue((collectionId, name), out var versions))
        {
            return null;
        }
        var result = Find(versions, snapshot, record => record.Document is { } document && document.CollectionId == collectionId && document.Name == name);
        if (versions.Count == 0)
        {
            Retire(versions);
        }
        return result;
    }

    private Found? Find(Versions versions, TransactionSnapshot snapshot, Func<CatalogRecord, bool> matches)
    {
        // Lock order: model writer lock, catalog monitor, storage page latches.
        // Undo closes each storage page latch before entering this monitor; this monitor never spans gate acquisition or a lock wait. Maintenance runs after the purge gate exits.
        long before = _recordReadCount;
        var result = Select(versions, snapshot, matches);
        // Three reads suffice for a current lookup, including cleanup and an undone head.
        int probes = (int)Math.Min(versions.Count, Math.Max(0L, 3 - (_recordReadCount - before)));
        for (int i = 0; i < probes; i++)
        {
            var candidate = versions.NextSweep()!;
            if (Read(candidate, matches) is null) { versions.Remove(candidate); }
        }
        return result;
    }

    private Found? Select(Versions versions, TransactionSnapshot snapshot, Func<CatalogRecord, bool> matches)
    {
        Found? best = null;
        var head = versions.Current;
        bool known = versions.TerminalKnown;
        for (var reference = head; reference is not null;)
        {
            var previous = reference.Previous;
            bool predecessorKnown = known && reference.PredecessorKnown;
            // Query existing coordinator state by sequence; no directory reference owns a
            // transaction or its snapshot. Deferred undo remains pending to every reader.
            if (IsAborted(reference.Writer))
            {
                versions.Remove(reference);
                known = predecessorKnown;
                reference = previous;
                continue;
            }
            var record = Read(reference, matches);
            if (record is null)
            {
                versions.Remove(reference);
                if (known && !ReferenceEquals(reference, head))
                {
                    // This is the committed predecessor, not an aborted newest publication.
                    // Its reclamation proves every older publication is below the purge
                    // horizon too. A recreated head may still be pending above this suffix.
                    if (versions.Current is null || ReferenceEquals(versions.Current, previous))
                    {
                        versions.Discard();
                    }
                    return null;
                }
            }
            else if (snapshot.IsVisible(reference.Writer))
            {
                if (record.Value.Deleter == TransactionSequence.None || !snapshot.IsVisible(record.Value.Deleter))
                {
                    var found = new Found(reference, record.Value.Record);
                    if (known) { return found; }
                    if (best is null || reference.Writer > best.Value.Reference.Writer) { best = found; }
                }
                else if (known) { return null; }
            }
            known = predecessorKnown;
            reference = previous;
        }
        return best;
    }

    private bool IsAborted(TransactionSequence writer)
    {
        if (_coordinator.VersionStore.PendingAbortedPurges.Contains(writer.Value)) { return true; }
        foreach (var context in _coordinator.GetOpenContexts())
        {
            if (context.Sequence == writer)
            {
                return context.State is TransactionState.RolledBack or TransactionState.Faulted;
            }
        }
        return false;
    }

    private void Track(Versions versions, Func<CatalogRecord, bool> matches, Action retire)
    {
        versions.Matches = matches;
        versions.Retire = retire;
        versions.MaintenanceNode = _maintenance.AddLast(versions);
    }

    private void Retire(Versions versions)
    {
        var node = versions.MaintenanceNode!;
        if (ReferenceEquals(_maintenanceCursor, node)) { _maintenanceCursor = node.Next; }
        _maintenance.Remove(node);
        versions.MaintenanceNode = null;
        versions.Retire();
    }

    // Test-only hook at the call site: no shipped assembly boundary is widened.
    internal Action? BeforeHistoryMaintenance { get; set; }

    // Model-local pass: the worker and deterministic catalog tests use the same boundary.
    internal long RunVersionPurgePass(CancellationToken cancellationToken)
    {
        Exception? purgeFailure = null;
        bool purgeCompleted = false;
        try
        {
            long total = _coordinator.RunVersionPurgePass(cancellationToken);
            purgeCompleted = true;
            return total;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            purgeFailure = exception;
            throw;
        }
        finally
        {
            // An uncaught fatal failure must escape without allocating or running more maintenance.
            if (purgeCompleted || purgeFailure is not null)
            {
                try { MaintainPurgedReferences(); }
                catch (Exception maintenanceFailure) when (purgeFailure is not null && maintenanceFailure is not OutOfMemoryException)
                {
                    // Let the original throw continue unchanged, including busy, cancellation and
                    // disposal classification. Cleanup remains available for separate diagnosis.
                    purgeFailure.Data["HistoryMaintenanceFailure"] = maintenanceFailure;
                }
            }
        }
    }

    internal void MaintainPurgedReferences()
    {
        BeforeHistoryMaintenance?.Invoke();
        lock (_sync)
        {
            // One reference per key per turn, round-robin: at most 128 record reads per
            // pass, independent of name count and historical peak. An idle name needs
            // no subsequent lookup to relinquish its purged versions.
            for (int probe = 0; probe < 128 && _maintenance.Count != 0; probe++)
            {
                var node = _maintenanceCursor ?? _maintenance.First!;
                _maintenanceCursor = node.Next;
                var versions = node.Value;
                var reference = versions.NextSweep();
                if (reference is not null && Read(reference, versions.Matches) is null)
                {
                    versions.Remove(reference);
                }
                if (versions.Count == 0) { Retire(versions); }
            }
        }
    }

    private (CatalogRecord Record, TransactionSequence Deleter)? Read(Reference reference, Func<CatalogRecord, bool> matches)
    {
        // Reclaimed slots/pages and changed identities are absence. CRC, I/O and live
        // decoding failures propagate, including during the bounded cleanup probes.
        _recordReadCount++;
        if (!_storage.TryReadRecord(reference.PageId, reference.SlotIndex, 0, out var bytes)) { return null; }
        if (bytes.Length < RecordVersionStamp.HeaderSize + 2)
        {
            DocumentCatalogCodec.Decode(bytes.Span, reference.PageId, reference.SlotIndex);
        }
        var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
        if (writer != reference.Writer) { return null; }
        var record = DocumentCatalogCodec.Decode(bytes.Span, reference.PageId, reference.SlotIndex);
        return matches(record) ? (record, deleter) : null;
    }

    private static void EnsureActive(TransactionContext context)
    {
        if (context.State != TransactionState.Active)
        {
            throw new InvalidOperationException(ErrorMessages.DocumentCatalogEnsureActiveFailure);
        }
    }

    private readonly record struct Found(Reference Reference, CatalogRecord Record);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Documents.Catalog.DocumentCatalog value)
        {
            _ = value;
        }
    }
}
