using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Internal;

/// <summary>
/// Stores blob chunks and catalog records on the shared page, journal, and recovery kernel.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("BlobStorage {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Blob.Internal.BlobStorage.DebugView))]
internal sealed class BlobStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    private BlobStorage(StorageStream data, StorageStream journal, StorageStream backup)
        : base(StorageModel.Blob, data, journal, backup) => Records = new BlobTransactionRecordSpace(this);

    // The coordinator shares this journal. Storage owns it.
    public StorageJournal WriteAheadJournal => WriteAheadLog;

    public TransactionRecordSpace Records { get; }

    internal Action<TransactionSequence, bool>? UndoScopesChanged { get; set; }

    // Called with the place and the bytes of a catalog record before the purge or an undo deletes it
    // (true), and before an undo takes its deletion back (false).
    internal Action<PageId, int, ReadOnlyMemory<byte>, bool>? VersionChanging { get; set; }

    // Called before a download reads the next chunk. Tests end the transaction or run the purge here.
    internal Action? ContentReading { get; set; }

    internal void RegisterWriteStream(TransactionContext context) => ((BlobTransactionRecordSpace)Records).RegisterWriteStream(context);
    internal void UnregisterWriteStream(TransactionContext context) => ((BlobTransactionRecordSpace)Records).UnregisterWriteStream(context);

    // Resolve durability before either initial page is written.
    public static BlobStorage Create(StorageStream data, StorageStream journal, StorageStream backup, string name, StorageCommitDurability? durability)
    {
        var storage = new BlobStorage(data, journal, backup);
        storage.ConfigureCommitDurability(durability, $"{nameof(BlobStorage)} ({name})");
        storage.InitializeNew((Name)name);
        return storage;
    }

    // Recovery needs the policy before its first flush. The engine defers checkpointing
    // until it has read the transaction records that truncation would discard.
    // The check reads the recovered pages before recovery writes them, so a file it refuses stays as it was.
    public static BlobStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen,
        StorageCommitDurability? durability, Action<BlobStorage>? validate = null)
    {
        var storage = new BlobStorage(data, journal, backup);
        try
        {
            storage.ConfigureCommitDurability(durability, nameof(BlobStorage));
            storage.OpenExisting(checkpointOnOpen, validate: validate is null ? null : () => validate(storage));
            return storage;
        }
        catch
        {
            storage.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Inserts a stamped metadata record into the catalog's owner-zero pages.
    /// </summary>
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, entry);

    // All reads use the kernel page checksum.
    public ReadOnlyMemory<byte> ReadEntry(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex);

    public void UpdateEntry(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> entry)
        => UpdateRecord(transaction, pageId, slotIndex, entry);

    // Deleting the last record returns the page to the free map.
    public void DeleteEntry(StorageTransaction transaction, PageId pageId, int slotIndex)
        => DeleteRecord(transaction, pageId, slotIndex);

    // A nonzero location packs the page into the high 48 bits and the slot into the low 16.
    public static ulong PackLocation(PageId pageId, int slotIndex)
        => ((ulong)(long)pageId << 16) | checked((ushort)slotIndex);

    public static (PageId PageId, int SlotIndex) UnpackLocation(ulong location)
        => ((PageId)(long)(location >> 16), (int)(location & 0xffff));

    // The stream retains cancellation for its lifetime. Between two writes it holds one chunk buffer.
    // On disposal complete publishes the metadata and commits an automatic transaction.
    // On failure abort receives the same error the stream throws, so an explicit
    // transaction can report what caused its abort.
    public Stream OpenWrite(TransactionCoordinator coordinator, TransactionContext context,
        Func<BlobContentReference, Func<StorageTransaction, ulong>?, ValueTask> complete, Func<Exception, ValueTask> abort, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(complete);
        ArgumentNullException.ThrowIfNull(abort);
        cancellationToken.ThrowIfCancellationRequested();
        return new BlobWriteStream(this, coordinator, context, complete, abort, cancellationToken);
    }

    // The caller pins a visible chain. onDispose releases the snapshot when the stream closes.
    public Stream OpenRead(BlobContentReference content, Func<ValueTask>? onDispose = null)
        => new BlobReadStream(this, content, onDispose);

    /// <summary>
    /// Tombstones the chunks of a content and keeps them for the readers of older snapshots until the version purge.
    /// </summary>
    /// <returns>
    /// The tombstones of the last chunks, or null when there are none. The caller runs them in the bracket that
    /// changes the catalog, so the end of a small blob is one change of the storage.
    /// </returns>
    public async ValueTask<Action<StorageTransaction>?> TombstoneContentAsync(TransactionCoordinator coordinator, TransactionContext context,
        BlobContentReference content, CancellationToken cancellationToken = default)
    {
        ulong location = content.Head;
        long remaining = content.Length;
        List<(PageId Page, int Slot, ReadOnlyMemory<byte> Bytes)>? chunks = null;
        while (location != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunks?.Count == ChunksPerBracket)
            {
                await coordinator.ApplyStatementAsync(context, bracket => { Tombstone(bracket); return true; }, cancellationToken).ConfigureAwait(false);
                chunks.Clear();
            }
            var (page, slot) = UnpackLocation(location);
            try
            {
                var bytes = ReadEntry(page, slot);
                var chunk = BlobChunkCodec.Decode(bytes, remaining, page, slot);
                (chunks ??= []).Add((page, slot, bytes));
                remaining -= chunk.Payload.Length;
                location = chunk.Next;
            }
            catch (Exception error) when (context.State != TransactionState.Active)
            {
                // The transaction has ended on another thread, and the purge may have taken the chunk since.
                throw new TransactionAbortedException(ErrorMessages.OperationTransactionInactive, error);
            }
        }
        if (remaining != 0)
        {
            throw new StorageCorruptionException(ErrorMessages.StorageTombstoneContentAsyncFailure);
        }
        return chunks is null ? null : Tombstone;

        void Tombstone(StorageTransaction bracket)
        {
            foreach (var (page, slot, bytes) in chunks!)
            {
                UpdateEntry(bracket, page, slot, RecordVersionStamp.WithDeleter(bytes.Span, context.Sequence));
                coordinator.VersionStore.RecordTombstoned(context.Sequence, page, slot);
            }
        }
    }

    /// <summary>
    /// The most chunks that one bracket stores or tombstones. Every bracket enters the coordinator's apply gate once,
    /// so more chunks mean fewer turns at the gate, and a longer turn that the other writers wait for.
    /// </summary>
    internal const int ChunksPerBracket = 16;

    /// <summary>
    /// The owner of every content chunk page. Bit 63 keeps chunk pages out of the owner-zero
    /// catalog scan.
    /// </summary>
    /// <remarks>
    /// One owner for all transactions, never one per transaction: the kernel fills only an owner's
    /// current write page, so a per-transaction owner gave every upload a page of its own, and a
    /// 2 KiB blob took a whole 8 KiB page that no later transaction wrote to. PostgreSQL keeps its
    /// insert target per relation for the same reason, the "one-tuple-per-page syndrome"
    /// (<c>src/backend/access/heap/hio.c</c>, <c>RelationGetBufferForTuple</c>). Visibility is per
    /// record (the stamped writer and deleter), and every chunk bracket runs under the coordinator's
    /// apply gate, so transactions sharing a page need no further coordination.
    /// </remarks>
    internal const ulong ContentOwner = 1UL << 63;

    internal (PageId PageId, int SlotIndex) InsertChunk(StorageTransaction transaction, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, ContentOwner, entry);

    internal (PageId PageId, int SlotIndex) InsertOwned(StorageTransaction transaction, ulong owner, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, owner, entry);

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Blob.Internal.BlobStorage _target;

        public DebugView(global::Assimalign.Cohesion.Database.Blob.Internal.BlobStorage value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionRecordSpace Records => _target.Records;
        public global::Assimalign.Cohesion.Database.Storage.StorageId Id => _target.Id;
        public global::Assimalign.Cohesion.Database.Storage.Name Name => _target.Name;
        public global::Assimalign.Cohesion.Database.Storage.StorageModel Model => _target.Model;
    }
}
