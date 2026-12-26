using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Blob.Internal;

/// <summary>
/// The snapshot-visible container and blob metadata of one logical database.
/// </summary>
/// <remarks>
/// Mutations join the supplied logical transaction and do not commit it. The caller
/// acquires model locks and resolves write conflicts before invoking a mutation.
/// Listing uses the metadata directory and never traverses blob content.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("BlobCatalog")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Internal.BlobCatalog.DebugView))]
internal sealed class BlobCatalog
{
    private readonly BlobStorage _storage;
    private readonly TransactionCoordinator _coordinator;

    // The stored versions of all records by name. The blobs of a container lie under its id, and the
    // containers themselves under no id.
    private readonly RecordDirectory<BlobContainerMetadata> _containers = new();
    private readonly RecordDirectory<BlobContentVersion> _blobs = new();

    // Writers with a savepoint, who can go back to a version that they have replaced.
    private readonly ConcurrentDictionary<TransactionSequence, bool> _savepointWriters = new();

    // Media types seen last, each in the place of its hash. Most blobs share a few of them, and each
    // record would bring its own copy of the text. Only a writer and the open use the table.
    private readonly string?[] _contentTypes = new string?[64];

    // An observation for this assembly's tests.
    internal IEnumerable<(ulong Location, TransactionSequence Writer, TransactionSequence Deleter)> CachedVersions
        => _containers.EnumerateVersions().Concat(_blobs.EnumerateVersions());

    private BlobCatalog(BlobStorage storage, TransactionCoordinator coordinator)
    {
        _storage = storage;
        _coordinator = coordinator;
    }

    /// <summary>
    /// Loads the metadata directory after the recovery scrub of the coordinator, which must be bound to
    /// the same storage and record space. The caller keeps the ownership of both.
    /// </summary>
    /// <exception cref="BlobCatalogException">A stored catalog record is malformed or unsupported.</exception>
    public static BlobCatalog Open(BlobStorage storage, TransactionCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(coordinator);
        var catalog = new BlobCatalog(storage, coordinator);
        // Owner zero is exclusively metadata; opening never materializes chunks.
        using var iterator = storage.GetUnitIterator(0);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            var record = BlobCatalogCodec.Decode(unit.Data.Span, unit.PageId, unit.SlotIndex);
            var (writer, deleter) = RecordVersionStamp.ReadStamps(unit.Data.Span);

            // Recovery has cleared the deleters of transactions that did not commit. A version that
            // still has one is deleted for every transaction to come, and waits for the purge.
            if (deleter == TransactionSequence.None) { catalog.Publish(record, (unit.PageId, unit.SlotIndex), writer); }
        }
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
        var record = BlobCatalogCodec.Decode(bytes.Span, page, slot);
        if (record.Blob is { } blob) { Change(_blobs, blob.ContainerId, blob.Name); }
        else if (record.Container is { } container) { Change(_containers, Guid.Empty, container.Name); }

        void Change<TRecord>(RecordDirectory<TRecord> directory, Guid parent, string name)
        {
            var (writer, deleter) = RecordVersionStamp.ReadStamps(bytes.Span);
            ulong location = BlobStorage.PackLocation(page, slot);

            // The purge deletes only what a transaction has deleted. An undo has taken the writer's own
            // deletion back before it takes back the version.
            if (deleting) { directory.Remove(parent, name, location, writer, undo: deleter == TransactionSequence.None); }
            else { directory.Restore(parent, name, location, writer, deleter); }
        }
    }

    public BlobContainerMetadata? FindContainer(string name, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(snapshot);
        return _containers.Find(Guid.Empty, name, snapshot)?.Record;
    }

    /// <summary>
    /// Lists containers visible through a snapshot, ordered by ordinal name.
    /// </summary>
    public IReadOnlyList<BlobContainerMetadata> GetContainers(TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return [.. EnumerateContainers(snapshot)];
    }

    // The same containers one after the other. Nothing is held between two of them, so a caller can
    // write each to its peer first. The snapshot has to stay pinned to the end.
    internal IEnumerable<BlobContainerMetadata> EnumerateContainers(TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
        => _containers.Enumerate(Guid.Empty, snapshot, cancellationToken: cancellationToken).Select(found => found.Version.Record);

    public async ValueTask SaveContainerAsync(BlobContainerMetadata container, TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(container.Name);
        if (container.Id == Guid.Empty)
        {
            throw new ArgumentException(ErrorMessages.BlobCatalogSaveContainerAsyncArgument, nameof(container));
        }
        if (container.Owner is not (DatabaseObjectOwner.Adhoc or DatabaseObjectOwner.Schema)
            || (container.Owner == DatabaseObjectOwner.Schema && string.IsNullOrWhiteSpace(container.OwningSchema)))
        {
            throw new ArgumentException(ErrorMessages.BlobCatalogSaveContainerAsyncArgument2, nameof(container));
        }

        var previous = _containers.Find(Guid.Empty, container.Name, context.Snapshot);
        await SaveAsync(new CatalogRecord(container, null), previous, context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The caller enforces ownership and deletes the contained blobs in the same transaction.
    /// </summary>
    public async ValueTask DeleteContainerAsync(Guid containerId, TransactionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = _containers.Enumerate(Guid.Empty, context.Snapshot, cancellationToken: cancellationToken)
            .FirstOrDefault(found => found.Version.Record.Id == containerId).Version;
        await DeleteAsync(previous, context, cancellationToken).ConfigureAwait(false);
    }

    public BlobCatalogEntry? FindBlob(Guid containerId, string name, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(snapshot);
        return _blobs.Find(containerId, name, snapshot) is { } version ? Entry(containerId, name, version.Record) : null;
    }

    /// <summary>
    /// Lists visible blobs in ordinal name order with an optional ordinal prefix.
    /// </summary>
    public IReadOnlyList<BlobCatalogEntry> GetBlobs(Guid containerId, string? prefix, TransactionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var result = new List<BlobCatalogEntry>();
        var range = prefix is null ? null : new RecordNameRange(prefix, true, null, false);
        foreach (var (name, version) in _blobs.Enumerate(containerId, snapshot, range))
        {
            if (prefix is not null && !name.StartsWith(prefix, StringComparison.Ordinal)) { break; }
            result.Add(Entry(containerId, name, version.Record));
        }
        return result;
    }

    // Whether two snapshots see the same version of every blob of a container.
    internal bool SeesSameBlobs(Guid containerId, TransactionSnapshot first, TransactionSnapshot second)
        => _blobs.EnumerateHistories(containerId).All(history => ReferenceEquals(history.Find(first), history.Find(second)));

    internal (long BlobCount, long TotalBytes, DateTimeOffset? LastModified) GetContainerStatistics(
        Guid containerId, TransactionSnapshot snapshot, CancellationToken cancellationToken)
    {
        long count = 0;
        long bytes = 0;
        DateTimeOffset? lastModified = null;
        foreach (var (_, version) in _blobs.Enumerate(containerId, snapshot, cancellationToken: cancellationToken))
        {
            count++;
            bytes = checked(bytes + version.Record.Length);
            if (lastModified is null || version.Record.ModifiedAt > lastModified) { lastModified = version.Record.ModifiedAt; }
        }
        return (count, bytes, lastModified);
    }

    /// <summary>
    /// Stores a version of a blob.
    /// </summary>
    /// <param name="blob">The version. The head that <paramref name="content"/> returns replaces its head.</param>
    /// <param name="context">The writer.</param>
    /// <param name="cancellationToken">Cancels the wait for the storage.</param>
    /// <param name="content">Changes stored content in the same bracket and returns the head of this version's content.</param>
    public async ValueTask SaveBlobAsync(BlobCatalogEntry blob, TransactionContext context, CancellationToken cancellationToken = default,
        Func<StorageTransaction, ulong>? content = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(blob.Name);
        if (blob.ContainerId == Guid.Empty || blob.Length < 0
            || (content is null && (blob.Length == 0) != (blob.HeadLocation == 0)))
        {
            throw new ArgumentException(ErrorMessages.BlobCatalogSaveBlobAsyncArgument, nameof(blob));
        }

        var previous = _blobs.Find(blob.ContainerId, blob.Name, context.Snapshot);
        await SaveAsync(new CatalogRecord(null, blob), previous, context, cancellationToken, content).ConfigureAwait(false);
    }

    /// <summary>
    /// Tombstones the record of a blob.
    /// </summary>
    /// <param name="containerId">The container.</param>
    /// <param name="name">The blob.</param>
    /// <param name="context">The writer. It tombstones the content too.</param>
    /// <param name="cancellationToken">Cancels the wait for the storage.</param>
    /// <param name="content">Tombstones the rest of the content in the same bracket.</param>
    public async ValueTask DeleteBlobAsync(Guid containerId, string name, TransactionContext context, CancellationToken cancellationToken = default,
        Action<StorageTransaction>? content = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(context);
        await DeleteAsync(_blobs.Find(containerId, name, context.Snapshot), context, cancellationToken, content).ConfigureAwait(false);
    }

    private async ValueTask SaveAsync<TRecord>(CatalogRecord record, RecordVersion<TRecord>? previous, TransactionContext context,
        CancellationToken cancellationToken, Func<StorageTransaction, ulong>? content = null)
    {
        byte[]? bytes = content is null ? BlobCatalogCodec.Encode(record, context.Sequence) : null;
        await _coordinator.ApplyStatementAsync(context, bracket =>
        {
            if (content is not null)
            {
                record = record with { Blob = record.Blob!.Value with { HeadLocation = content(bracket) } };
                bytes = BlobCatalogCodec.Encode(record, context.Sequence);
            }
            if (previous is not null) { Tombstone(bracket, previous.Location, context.Sequence); }
            var inserted = _storage.InsertEntry(bracket, bytes);
            _coordinator.VersionStore.RecordCreated(context.Sequence, inserted.PageId, inserted.SlotIndex);
            return ValueTask.FromResult(inserted);
        }, cancellationToken: cancellationToken, committed: place =>
        {
            // Not before the bracket, which can still fail, and not after the apply: the transaction can
            // end on another thread then, and its undo has to find the change here. No other transaction
            // sees it before its writer commits.
            DirectoryChanging?.Invoke();
            if (previous is not null) { previous.Deleter = context.Sequence; }
            Publish(record, place, context.Sequence);
        }).ConfigureAwait(false);
    }

    private async ValueTask DeleteAsync<TRecord>(RecordVersion<TRecord>? previous, TransactionContext context, CancellationToken cancellationToken,
        Action<StorageTransaction>? content = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (previous is null) { return; }
        await _coordinator.ApplyStatementAsync(context, bracket =>
        {
            content?.Invoke(bracket);
            Tombstone(bracket, previous.Location, context.Sequence);
            return ValueTask.FromResult(true);
        }, cancellationToken: cancellationToken, committed: _ =>
        {
            DirectoryChanging?.Invoke();
            previous.Deleter = context.Sequence;
        }).ConfigureAwait(false);
    }

    // Runs between the commit of a change in the storage and the change of the directory.
    internal Action? DirectoryChanging { get; set; }

    private void Tombstone(StorageTransaction bracket, ulong location, TransactionSequence writer)
    {
        var (page, slot) = BlobStorage.UnpackLocation(location);
        var tombstoned = RecordVersionStamp.WithDeleter(_storage.ReadEntry(page, slot).Span, writer);
        _storage.UpdateEntry(bracket, page, slot, tombstoned);
        _coordinator.VersionStore.RecordTombstoned(writer, page, slot);
    }

    // Enters a stored version in the directory of its kind.
    private void Publish(CatalogRecord record, (PageId PageId, int SlotIndex) place, TransactionSequence writer)
    {
        ulong location = BlobStorage.PackLocation(place.PageId, place.SlotIndex);
        bool keepOwn = _savepointWriters.ContainsKey(writer);
        if (record.Blob is { } blob)
        {
            var content = new BlobContentVersion(blob.Length, Share(blob.ContentType), blob.ETag, blob.CreatedAt, blob.ModifiedAt,
                blob.Checksum, blob.HeadLocation);
            _blobs.Publish(blob.ContainerId, blob.Name, new(location, writer, content), keepOwn);
        }
        else if (record.Container is { } container)
        {
            _containers.Publish(Guid.Empty, container.Name, new(location, writer, container), keepOwn);
        }
    }

    // The same text as the one that an earlier blob holds, when it is still in the table.
    private string? Share(string? contentType)
    {
        if (contentType is null) { return null; }
        ref string? place = ref _contentTypes[(uint)contentType.GetHashCode() % _contentTypes.Length];
        if (place is { } kept && kept == contentType) { return kept; }
        return place = contentType;
    }

    private static BlobCatalogEntry Entry(Guid containerId, string name, in BlobContentVersion version)
        => new(containerId, name, version.Length, version.ContentType, version.ETag, version.CreatedAt, version.ModifiedAt,
            version.Checksum, version.HeadLocation);

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Blob.Internal.BlobCatalog value)
        {
            _ = value;
        }
    }
}
