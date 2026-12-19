using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Storage;

/// <summary>Stores document chunks and catalog records on the shared page, journal, and recovery kernel.</summary>
public sealed partial class DocumentStorage : Assimalign.Cohesion.Database.Storage.Storage
{
    /// <summary>Gets the journal used by this storage and its logical transaction coordinator.</summary>
    public StorageJournal WriteAheadJournal => WriteAheadLog;

    /// <summary>Gets the shared version store's record adapter.</summary>
    public TransactionRecordSpace Records { get; }

    internal Action<TransactionSequence, bool>? UndoScopesChanged { get; set; }
    internal Action<PageId, int, ReadOnlyMemory<byte>>? CreatedVersionUndone { get; set; }
    internal void RegisterWriteStream(TransactionContext context) => ((DocumentTransactionRecordSpace)Records).RegisterWriteStream(context);
    internal void UnregisterWriteStream(TransactionContext context) => ((DocumentTransactionRecordSpace)Records).UnregisterWriteStream(context);

    /// <summary>Opens an existing document file set through shared physical recovery.</summary>
    /// <param name="data">The data stream.</param>
    /// <param name="journal">The journal stream.</param>
    /// <param name="backup">The backup stream.</param>
    /// <param name="checkpointOnOpen">Whether to checkpoint immediately; engines pass false until logical recovery completes.</param>
    /// <returns>The recovered storage.</returns>
    public static DocumentStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen)
        => Open(data, journal, backup, checkpointOnOpen, null);

    /// <summary>Opens a document file set with durability resolved before recovery.</summary>
    /// <param name="data">The data stream.</param>
    /// <param name="journal">The journal stream.</param>
    /// <param name="backup">The backup stream.</param>
    /// <param name="checkpointOnOpen">Whether to checkpoint immediately.</param>
    /// <param name="durability">The requested durability, or null to derive it from the backing store.</param>
    /// <returns>The recovered storage.</returns>
    /// <remarks>A read-only data stream opens a recovered probe: original bytes never change and mutations are refused (#1744).</remarks>
    public static DocumentStorage Open(StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen, StorageCommitDurability? durability)
    {
        var storage = new DocumentStorage(data, journal, backup);
        storage.ConfigureCommitDurability(durability, nameof(DocumentStorage));
        storage.OpenExisting(checkpointOnOpen);
        return storage;
    }

    /// <summary>Opens an existing document file set, taking ownership of the streams.</summary>
    /// <param name="data">The data stream.</param>
    /// <param name="journal">The journal stream.</param>
    /// <param name="backup">The backup stream.</param>
    /// <param name="checkpointOnOpen">Whether to checkpoint immediately.</param>
    /// <returns>The recovered storage.</returns>
    public static DocumentStorage Open(Stream data, Stream journal, Stream backup, bool checkpointOnOpen)
        => Open(new StorageStream(data), new StorageStream(journal), new StorageStream(backup), checkpointOnOpen);

    /// <summary>Inserts a stamped metadata record into the catalog's owner-zero pages.</summary>
    /// <param name="transaction">The physical statement bracket.</param>
    /// <param name="entry">The complete stamped record.</param>
    /// <returns>The record's physical location.</returns>
    public (PageId PageId, int SlotIndex) InsertEntry(StorageTransaction transaction, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, entry);

    /// <summary>Reads a record through the kernel's checksum-validated page path.</summary>
    /// <param name="pageId">The record's page.</param>
    /// <param name="slotIndex">The record's slot.</param>
    /// <returns>A copy of the record.</returns>
    public ReadOnlyMemory<byte> ReadEntry(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex);

    /// <summary>Replaces a record within a physical statement bracket.</summary>
    /// <param name="transaction">The physical statement bracket.</param>
    /// <param name="pageId">The record's page.</param>
    /// <param name="slotIndex">The record's slot.</param>
    /// <param name="entry">The replacement bytes.</param>
    public void UpdateEntry(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> entry)
        => UpdateRecord(transaction, pageId, slotIndex, entry);

    /// <summary>Reclaims a record, returning its page to the free map when empty.</summary>
    /// <param name="transaction">The physical statement bracket.</param>
    /// <param name="pageId">The record's page.</param>
    /// <param name="slotIndex">The record's slot.</param>
    public void DeleteEntry(StorageTransaction transaction, PageId pageId, int slotIndex)
        => DeleteRecord(transaction, pageId, slotIndex);

    /// <summary>Packs a page and slot into a stable, nonzero content location.</summary>
    /// <param name="pageId">The page identifier.</param>
    /// <param name="slotIndex">The slot index.</param>
    /// <returns>The page in the high 48 bits and the slot in the low 16 bits.</returns>
    public static ulong PackLocation(PageId pageId, int slotIndex)
        => ((ulong)(long)pageId << 16) | checked((ushort)slotIndex);

    /// <summary>Decodes a packed content location.</summary>
    /// <param name="location">The packed location.</param>
    /// <returns>The page and slot.</returns>
    public static (PageId PageId, int SlotIndex) UnpackLocation(ulong location)
        => ((PageId)(long)(location >> 16), (int)(location & 0xffff));

    /// <summary>Opens a bounded-memory upload in the caller's logical transaction.</summary>
    /// <param name="coordinator">The database's coordinator.</param>
    /// <param name="context">The logical transaction spanning all chunks and metadata.</param>
    /// <param name="complete">Publishes metadata and, for an automatic transaction, commits after successful disposal.</param>
    /// <param name="abort">Aborts the logical transaction after any upload failure.</param>
    /// <param name="cancellationToken">Cancellation retained for the upload's entire lifetime.</param>
    /// <returns>A non-seekable writable stream holding one chunk buffer.</returns>
    /// <remarks>
    /// The raw stream checks surrogate escapes across chunks. A write, flush or disposal that
    /// detects an unpaired surrogate aborts the upload and throws <see cref="System.Text.Json.JsonException"/>.
    /// Use <see cref="WriteContentAsync"/> for full document validation before any chunk is written.
    /// </remarks>
    public Stream OpenWrite(TransactionCoordinator coordinator, TransactionContext context,
        Func<DocumentContentReference, ValueTask> complete, Func<ValueTask> abort, CancellationToken cancellationToken = default)
        => OpenWrite(coordinator, context, complete, abort, cancellationToken, contentValidated: false);

    private Stream OpenWrite(TransactionCoordinator coordinator, TransactionContext context,
        Func<DocumentContentReference, ValueTask> complete, Func<ValueTask> abort, CancellationToken cancellationToken, bool contentValidated)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(complete);
        ArgumentNullException.ThrowIfNull(abort);
        cancellationToken.ThrowIfCancellationRequested();
        return new DocumentWriteStream(this, coordinator, context, complete, abort, cancellationToken) { ContentValidated = contentValidated };
    }

    /// <summary>Opens a bounded-memory download over an already-visible content reference.</summary>
    /// <param name="content">The content selected by the caller's snapshot.</param>
    /// <param name="onDispose">Releases the snapshot that pins the chain until the stream closes.</param>
    /// <returns>A non-seekable readable stream.</returns>
    public Stream OpenRead(DocumentContentReference content, Func<ValueTask>? onDispose = null)
        => new DocumentReadStream(this, content, onDispose);

    /// <summary>Tombstones a chain one chunk per physical bracket, preserving snapshot readers until version purge.</summary>
    /// <param name="coordinator">The database's coordinator.</param>
    /// <param name="context">The logical deleting transaction.</param>
    /// <param name="content">The chain being deleted or replaced.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task representing the tombstone operation.</returns>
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
}

