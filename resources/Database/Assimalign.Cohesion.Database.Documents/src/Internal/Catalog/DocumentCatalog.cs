using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Transactions.Internal;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// The snapshot-visible collection and document metadata of one logical database.
/// </summary>
/// <remarks>
/// Mutations join the supplied logical transaction and do not commit it. The caller
/// acquires model locks and resolves write conflicts before invoking a mutation.
/// Listing uses the metadata directory and never traverses document content.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentCatalog")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalog.DebugView))]
internal sealed partial class DocumentCatalog
{
    private readonly DocumentStorage _storage;
    private readonly TransactionCoordinator _coordinator;

    // The stored versions of all records by name. The documents and the index definitions of a
    // collection lie under its id, and the collections themselves under no id.
    private readonly RecordDirectory<DocumentCollectionMetadata> _collections = new();
    private readonly RecordDirectory<DocumentContentVersion> _documents = new();
    private readonly RecordDirectory<DocumentIndexMetadata> _indexDefinitions = new();

    // Writers with a savepoint, who can go back to a version that they have replaced.
    private readonly ConcurrentDictionary<TransactionSequence, bool> _savepointWriters = new();

    // An observation for this assembly's tests.
    internal IEnumerable<(ulong Location, TransactionSequence Writer, TransactionSequence Deleter)> CachedVersions
        => _collections.EnumerateVersions().Concat(_documents.EnumerateVersions()).Concat(_indexDefinitions.EnumerateVersions());

    private DocumentCatalog(DocumentStorage storage, TransactionCoordinator coordinator)
    {
        _storage = storage;
        _coordinator = coordinator;
        _forgetIndexes = ForgetIndexes;
        IndexPruning = BTreePruneQueue.Create(storage, () => coordinator.PruneBound,
            (owner, name) => Indexes.TryGetIndex(owner, name, out var tree) ? tree : null);
    }

    /// <summary>
    /// Use the coordinator bound to the same storage and record space. Before admitting operations,
    /// attach live trees and durably detach abandoned registrations or insert orphan receipts.
    /// </summary>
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

            // Recovery has cleared the deleters of transactions that did not commit. A version that
            // still has one is deleted for every transaction to come, and waits for the purge.
            if (deleter == TransactionSequence.None) { catalog.Publish(record, (unit.PageId, unit.SlotIndex), writer); }
            else if (record.Index is { } dropped) { catalog.NoteOwners(dropped); }
        }
        catalog.OpenIndexes();
        catalog.CollectAbandonedIndexOwners();
        storage.UndoScopesChanged = catalog.UndoScopesChanged;
        storage.VersionChanging = catalog.VersionChanging;
        return catalog;
    }

    private void UndoScopesChanged(TransactionSequence writer, bool active)
    {
        if (active) { _savepointWriters.TryAdd(writer, true); }
        else { _savepointWriters.TryRemove(writer, out _); }
    }

    // The purge deletes a version, and an undo does the same or takes a deletion back. The directory
    // follows before the stored record changes. A version that its own writer has replaced may have left
    // it earlier. When the change of the record fails, it is tried again, and until then the directory is
    // ahead of the storage. No snapshot sees that: what the purge deletes is deleted for all of them, and
    // a transaction whose undo has failed stays in flight for all others and runs no statement itself.
    private void VersionChanging(PageId page, int slot, ReadOnlyMemory<byte> bytes, bool deleting)
    {
        var record = DocumentCatalogCodec.Decode(bytes.Span, page, slot);
        if (record.Document is { } document) { Change(_documents, document.CollectionId, document.Name); }
        else if (record.Collection is { } collection) { Change(_collections, Guid.Empty, collection.Name); }
        else if (record.Index is { } index) { Change(_indexDefinitions, index.CollectionId, index.Name); }

        void Change<TRecord>(RecordDirectory<TRecord> directory, Guid parent, string name)
        {
            var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
            ulong location = DocumentStorage.PackLocation(page, slot);

            // The purge deletes only what a transaction has deleted. An undo has taken the writer's own
            // deletion back before it takes back the version.
            if (deleting) { directory.Remove(parent, name, location, writer, undo: deleter == TransactionSequence.None); }
            else { directory.Restore(parent, name, location, writer, deleter); }
        }
    }

    /// <summary>
    /// Checks catalog headers, index registrations and the formats of live B+Trees,
    /// full-text, vector, planar and geospatial indexes. The engine calls this before recovery writes any pages.
    /// <see cref="Open"/> checks again as it attaches the indexes. Registration records
    /// carry no MVCC stamps, so they read the same before and after the recovery scrub.
    /// </summary>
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

    public DocumentCollectionMetadata? FindCollection(string name, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(snapshot);
        return _collections.Find(Guid.Empty, name, snapshot)?.Record;
    }

    /// <summary>
    /// Lists collections visible through a snapshot, ordered by ordinal name.
    /// </summary>
    public IReadOnlyList<DocumentCollectionMetadata> GetCollections(TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return [.. _collections.Enumerate(Guid.Empty, snapshot).Select(found => found.Version.Record)];
    }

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

        EnsureActive(context);
        var previous = _collections.Find(Guid.Empty, collection.Name, context.Snapshot);
        await SaveAsync(new CatalogRecord(collection, null), previous, [], context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The caller enforces ownership and deletes the contained documents in the same transaction.
    /// </summary>
    public async ValueTask DeleteCollectionAsync(Guid collectionId, TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureActive(context);
        var previous = _collections.Enumerate(Guid.Empty, context.Snapshot, cancellationToken: cancellationToken)
            .FirstOrDefault(found => found.Version.Record.Id == collectionId).Version;
        await DeleteAsync(previous, [], context, cancellationToken).ConfigureAwait(false);
    }

    public DocumentCatalogEntry? FindDocument(Guid collectionId, string name, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(snapshot);
        return _documents.Find(collectionId, name, snapshot) is { } version ? Entry(collectionId, name, version) : null;
    }

    /// <summary>
    /// Lists visible documents in ordinal name order with an optional ordinal prefix.
    /// </summary>
    public IReadOnlyList<DocumentCatalogEntry> GetDocuments(Guid collectionId, string? prefix, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var result = new List<DocumentCatalogEntry>();
        var range = prefix is null ? null : new RecordNameRange(prefix, true, null, false);
        foreach (var (document, _) in EnumerateDocuments(collectionId, snapshot, range))
        {
            if (prefix is not null && !document.Name.StartsWith(prefix, StringComparison.Ordinal)) { break; }
            result.Add(document);
        }
        return result;
    }

    // The first visible documents in the order of their ids, and whether these are all.
    internal (IReadOnlyList<DocumentCatalogEntry> Entries, bool Complete) GetDocumentSample(Guid collectionId, TransactionSnapshot snapshot,
        int limit, Action<long> reserve, CancellationToken cancellationToken)
    {
        reserve(384);
        var entries = new List<DocumentCatalogEntry>();
        foreach (var (document, _) in EnumerateDocuments(collectionId, snapshot, cancellationToken: cancellationToken))
        {
            if (entries.Count == limit) { return (entries, false); }

            // An entry with its id, and the list while it grows.
            reserve(320 + 2L * document.Name.Length);
            entries.Add(document);
        }
        return (entries, true);
    }

    // The names of all collections in ordinal order, whichever snapshot sees them.
    internal IEnumerable<string> GetCollectionNames() => _collections.EnumerateHistories(Guid.Empty).Select(history => history.Name);

    /// <summary>
    /// Saves the chunk reference and maintains the indexes in the writer's transaction. The image holds the
    /// content behind the reference, and it is disposed before the save.
    /// Index maintenance shares the remaining statement grant (CD05018). A point outside
    /// the planar extent fails with CD02032. Text terms and vectors have separate size limits.
    /// </summary>
    /// <returns>
    /// Null, or the id of a document whose unique value another transaction freed while the writer's snapshot still
    /// shows it. That is a write conflict, and nothing was saved.
    /// </returns>
    internal async ValueTask<string?> SaveDocumentAsync(DocumentCatalogEntry document, DocumentImage image, TransactionContext context,
        CancellationToken cancellationToken, long remainingMemory)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(document.Name);
        if (document.CollectionId == Guid.Empty || document.Length <= 0 || document.Length > int.MaxValue || document.HeadLocation == 0 || document.Version == 0)
        {
            throw new ArgumentException(ErrorMessages.CatalogSaveDocumentAsyncArgument, nameof(document));
        }

        EnsureActive(context);
        var previous = _documents.Find(document.CollectionId, document.Name, context.Snapshot);
        var changes = PrepareIndexChanges(document.CollectionId, document.Name, image,
            previous is null ? null : Entry(document.CollectionId, document.Name, previous),
            previous?.Location ?? 0, context.Snapshot, cancellationToken, remainingMemory);
        if (await CheckUniqueAsync(changes, document, context, cancellationToken).ConfigureAwait(false) is { } overtaken) { return overtaken; }
        await SaveAsync(new CatalogRecord(null, document), previous, changes, context, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// The caller tombstones the content chain in the same logical transaction.
    /// The indexes need the existing content, and reading it uses the remaining statement
    /// grant (CD05018).
    /// </summary>
    internal async ValueTask DeleteDocumentAsync(Guid collectionId, string name, TransactionContext context, CancellationToken cancellationToken,
        long remainingMemory)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(context);
        EnsureActive(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_documents.Find(collectionId, name, context.Snapshot) is not { } previous) { return; }
        var changes = PrepareIndexChanges(collectionId, name, null, Entry(collectionId, name, previous), previous.Location, context.Snapshot,
            cancellationToken, remainingMemory);
        await DeleteAsync(previous, changes, context, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SaveAsync<TRecord>(CatalogRecord record, RecordVersion<TRecord>? previous, List<IndexChange> changes,
        TransactionContext context, CancellationToken cancellationToken)
    {
        byte[] bytes = DocumentCatalogCodec.Encode(record, context.Sequence);
        await ApplyAsync(context, async bracket =>
        {
            if (previous is not null) { Tombstone(bracket, previous.Location, context.Sequence); }
            var inserted = _storage.InsertEntry(bracket, bytes);
            _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
            await ApplyIndexChangesAsync(changes, inserted, context, cancellationToken).ConfigureAwait(false);
            SaveRegistrations(bracket);
            return inserted;
        }, cancellationToken, place =>
        {
            // Not before the bracket, which can still fail, and not after the apply: the transaction can
            // end on another thread then, and its undo has to find the change here. No other transaction
            // sees it before its writer commits.
            DirectoryChanging?.Invoke();
            if (previous is not null) { previous.Deleter = context.Sequence; }
            Publish(record, place, context.Sequence);
        }).ConfigureAwait(false);
    }

    private async ValueTask DeleteAsync<TRecord>(RecordVersion<TRecord>? previous, List<IndexChange> changes, TransactionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (previous is null) { return; }
        await ApplyAsync(context, async bracket =>
        {
            Tombstone(bracket, previous.Location, context.Sequence);
            await ApplyIndexChangesAsync(changes, default, context, cancellationToken).ConfigureAwait(false);
            SaveRegistrations(bracket);
            return true;
        }, cancellationToken, _ =>
        {
            DirectoryChanging?.Invoke();
            previous.Deleter = context.Sequence;
        }).ConfigureAwait(false);
    }

    // Runs between the commit of a change in the storage and the change of the directory.
    internal Action? DirectoryChanging { get; set; }

    private void Tombstone(StorageTransaction bracket, ulong location, TransactionSequence writer)
    {
        var (page, slot) = DocumentStorage.UnpackLocation(location);
        var tombstoned = RecordVersionStamp.WithDeleter(_storage.ReadEntry(page, slot).Span, writer);
        _storage.UpdateEntry(bracket, page, slot, tombstoned);
        _coordinator.VersionStore.RecordTombstoned(writer, page, slot);
    }

    // Enters a stored version in the directory of its kind.
    private void Publish(CatalogRecord record, (PageId PageId, int SlotIndex) place, TransactionSequence writer)
    {
        ulong location = DocumentStorage.PackLocation(place.PageId, place.SlotIndex);
        bool keepOwn = _savepointWriters.ContainsKey(writer);
        if (record.Document is { } document)
        {
            var content = new DocumentContentVersion(document.Version, document.HeadLocation, (int)document.Length, document.Checksum);
            _documents.Publish(document.CollectionId, document.Name, new(location, writer, content), keepOwn);
        }
        else if (record.Collection is { } collection)
        {
            _collections.Publish(Guid.Empty, collection.Name, new(location, writer, collection), keepOwn);
        }
        else if (record.Index is { } index)
        {
            NoteOwners(index);
            _indexDefinitions.Publish(index.CollectionId, index.Name, new(location, writer, index), keepOwn);
        }
    }

    private static DocumentCatalogEntry Entry(Guid collectionId, string name, RecordVersion<DocumentContentVersion> version)
        => new(collectionId, name, version.Record.Version, version.Record.HeadLocation, version.Record.Length, version.Record.Checksum);

    // The documents of a collection that a snapshot sees, in the order of their ids or in the reverse order.
    internal IEnumerable<(DocumentCatalogEntry Entry, RecordVersion<DocumentContentVersion> Version)> EnumerateDocuments(Guid collectionId,
        TransactionSnapshot snapshot, RecordNameRange? range = null, bool descending = false, CancellationToken cancellationToken = default)
        => _documents.Enumerate(collectionId, snapshot, range, descending, cancellationToken)
            .Select(found => (Entry(collectionId, found.Name, found.Version), found.Version));

    // Whether two snapshots see the same version of every document of a collection.
    internal bool SeesSameDocuments(Guid collectionId, TransactionSnapshot first, TransactionSnapshot second, CancellationToken cancellationToken = default)
    {
        foreach (var history in _documents.EnumerateHistories(collectionId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReferenceEquals(history.Find(first), history.Find(second))) { return false; }
        }
        return true;
    }

    // The documents of a collection, visible or not: an upper bound for every snapshot.
    internal long GetDocumentCount(Guid collectionId) => _documents.GetNameCount(collectionId);

    // The same for a range of ids. A large count is not exact.
    internal (int Count, bool IsExact) CountDocuments(Guid collectionId, RecordNameRange range) => _documents.GetNameCount(collectionId, range);

    private static void EnsureActive(TransactionContext context)
    {
        if (context.State != TransactionState.Active)
        {
            throw new InvalidOperationException(ErrorMessages.DocumentCatalogEnsureActiveFailure);
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalog value)
        {
            _ = value;
        }
    }
}
