using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    // The coordinator shares this journal. Storage owns it.
    public StorageJournal WriteAheadJournal => WriteAheadLog;

    public TransactionRecordSpace Records { get; }

    internal Action<TransactionSequence, bool>? UndoScopesChanged { get; set; }

    // Called with the place and the bytes of a catalog record before the purge or an undo deletes it
    // (true), and before an undo takes its deletion back (false).
    internal Action<PageId, int, ReadOnlyMemory<byte>, bool>? VersionChanging { get; set; }

    internal void RegisterWriteStream(TransactionContext context) => ((DocumentTransactionRecordSpace)Records).RegisterWriteStream(context);
    internal void UnregisterWriteStream(TransactionContext context) => ((DocumentTransactionRecordSpace)Records).UnregisterWriteStream(context);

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

    // The caller validates the entire document before opening the stream. Cancellation
    // applies for its lifetime. Disposal publishes the chain through complete on success.
    internal Stream OpenWrite(TransactionCoordinator coordinator, TransactionContext context,
        Func<DocumentContentReference, ValueTask> complete, Func<ValueTask> abort, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(complete);
        ArgumentNullException.ThrowIfNull(abort);
        cancellationToken.ThrowIfCancellationRequested();
        return new DocumentWriteStream(this, coordinator, context, complete, abort, cancellationToken);
    }

    // The caller pins a visible chain. onDispose releases the snapshot when the stream closes.
    public Stream OpenRead(DocumentContentReference content, Func<ValueTask>? onDispose = null)
        => new DocumentReadStream(this, content, onDispose);

    /// <summary>
    /// Tombstones a chain one chunk per physical bracket, preserving snapshot readers until version purge.
    /// </summary>
    public async ValueTask TombstoneContentAsync(TransactionCoordinator coordinator, TransactionContext context,
        DocumentContentReference content, CancellationToken cancellationToken = default)
    {
        ulong location = content.Head;
        long remaining = content.Length;
        while (location != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (page, slot) = UnpackLocation(location);
            var bytes = ReadEntry(page, slot);
            var chunk = DocumentChunkCodec.Decode(bytes, remaining, page, slot);
            await coordinator.ApplyStatementAsync(context, bracket =>
            {
                UpdateEntry(bracket, page, slot, RecordVersionStamp.WithDeleter(bytes.Span, context.Sequence));
                coordinator.VersionStore.RecordTombstoned(context.Sequence, page, slot);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            remaining -= chunk.Payload.Length;
            location = chunk.Next;
        }
        if (remaining != 0)
        {
            throw new StorageCorruptionException(ErrorMessages.StorageTombstoneContentAsyncFailure);
        }
    }

    /// <summary>
    /// The owner of every content chunk page. Bit 63 keeps chunk pages out of the owner-zero catalog
    /// and owner-one tree-registration scans.
    /// </summary>
    /// <remarks>
    /// One owner for all transactions, never one per transaction: the kernel fills only an owner's
    /// current write page, so a per-transaction owner gave every transaction a page of its own, and
    /// a 180-byte document took a whole 8 KiB page that no later transaction wrote to. PostgreSQL
    /// keeps its insert target per relation for the same reason, the "one-tuple-per-page syndrome"
    /// (<c>src/backend/access/heap/hio.c</c>, <c>RelationGetBufferForTuple</c>). Visibility is per
    /// record (the stamped writer and deleter), and every chunk bracket runs under the coordinator's
    /// apply gate, so transactions sharing a page need no further coordination.
    /// </remarks>
    internal const ulong ContentOwner = 1UL << 63;

    internal (PageId PageId, int SlotIndex) InsertChunk(StorageTransaction transaction, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, ContentOwner, entry);

    internal (PageId PageId, int SlotIndex) InsertOwned(StorageTransaction transaction, ulong owner, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, owner, entry);
}

