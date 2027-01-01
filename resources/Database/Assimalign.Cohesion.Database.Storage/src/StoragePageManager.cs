using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Storage;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// Coordinates page-level operations for a storage file — allocation, deallocation, retrieval
/// and flushing — by managing the buffer pool, free space map, and storage stream together.
/// Every database model uses it, through <see cref="Storage.PageManager"/>, for its page storage.
/// </summary>
/// <remarks>
/// Page 0 is the file header (storage format 5). The storage rewrites its header slots in place
/// with positional writes that bypass the buffer pool, so a pooled copy of page 0 would be stale
/// after the next header write, and its page checksum is zero, so a stale or damaged copy would
/// never be caught. A write-back of one, or a journaled image of it that recovery replays, would
/// roll both header slots back. The manager therefore reserves page 0 in the free-space map and
/// refuses to pin or free it, whatever page id a caller (a damaged B-tree reference, say) hands it.
/// The owning storage creates and owns the manager; it is not disposable on its own.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StoragePageManager")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.StoragePageManager.DebugView))]
public sealed class StoragePageManager
{
    private readonly StorageStream _stream;
    private readonly StorageBufferPool _bufferPool;
    private readonly StorageFreeSpaceMap _freeSpaceMap;

    internal StoragePageManager(StorageStream stream, StorageBufferPool bufferPool, StorageFreeSpaceMap freeSpaceMap)
    {
        _stream = stream;
        _bufferPool = bufferPool;
        _freeSpaceMap = freeSpaceMap;

        // Never allocated: the file header is not a data page.
        _freeSpaceMap.MarkAllocated((PageId)0L);
    }

    /// <summary>
    /// Gets the total number of pages currently allocated in the storage file.
    /// </summary>
    public long PageCount => _freeSpaceMap.TotalPageCount;

    /// <summary>
    /// Gets the number of free (unallocated) pages available for use.
    /// </summary>
    public long FreePageCount => _freeSpaceMap.FreePageCount;

    /// <summary>
    /// Allocates a new page of the specified type from the storage file.
    /// </summary>
    /// <param name="type">The type of page to allocate.</param>
    /// <returns>A handle to the newly allocated page, pinned in the buffer pool.</returns>
    internal unsafe StoragePageHandle AllocatePage(PageType type, bool publish = true)
    {
        var pageId = _freeSpaceMap.Reserve();

        // Pin the page without reading it: every byte is cleared below, so the free page's
        // old content is never needed, and a free page whose last write a crash tore (an
        // unjournaled checkpoint anchor page) must not fail its checksum here (#1251).
        StoragePageHandle handle;
        try
        {
            PageReserved?.Invoke(pageId);
            handle = _bufferPool.PinForOverwrite(pageId, _stream);
        }
        catch
        {
            // No buffer was obtained or changed. In particular, pool exhaustion must
            // not leak the reserved id on every refused allocation (#1269).
            _freeSpaceMap.Free(pageId);
            throw;
        }

        try
        {
            // Now extend the stream to accommodate the new page. Grow only, under the pool's
            // extension gate, outside its mapping monitor: a concurrent allocation of a
            // higher page may already have extended it (a shorter length would cut that page
            // off), and an in-memory stream replaces its array when it grows, which would drop
            // a write-back landing in the old array. The backing handle serializes growth with
            // flush write-back too, which now runs outside the pool monitor.
            _bufferPool.EnsureLength(_stream, ((long)pageId + 1) * Page.Size);

            // Run the audit hook before changing the buffer: if it refuses the allocation,
            // a resident free page must keep its previous bytes and dirty version.
            WroteOutsideJournal?.Invoke((long)pageId);
            handle.BeginWrite(handle);

            // Initialize the fresh page (local copy shares the same pointer). The clear spans
            // the pool buffer's fixed size, never a length read from the page's own header.
            // Invariant A. Even reuse within a checkpoint interval starts at LSN zero.
            // A bracket reserves a Reclaimed page and images it before initialization.
            // Raw callers (bootstrap and checkpoint anchors) supply their own type.
            var page = handle.Page;
            new Span<byte>(page.Pointer, Page.Size).Clear();
            page.Id = (long)pageId;
            page.Type = type;
            handle.MarkDirty();
            if (publish) { _freeSpaceMap.Publish(pageId); }
            return handle;
        }
        catch
        {
            handle.Dispose();
            _freeSpaceMap.Free(pageId);
            throw;
        }
    }

    /// <summary>
    /// Invoked with a page this manager rewrites outside any storage transaction (<see cref="AllocatePage"/>,
    /// <see cref="FreePage"/>), so the owning storage's debug consistency check stops comparing the
    /// page with its journal records and exempts it from its audit of changes made outside a
    /// transaction until the next checkpoint writes it.
    /// </summary>
    internal Action<long>? WroteOutsideJournal;

    // Test rendezvous after reserving the identity, before a frame is initialized.
    // No map or pool monitor is held.
    internal Action<PageId>? PageReserved { get; set; }

    /// <summary>
    /// Returns a page to the free space map, making it available for reuse.
    /// </summary>
    /// <param name="pageId">The identifier of the page to free.</param>
    /// <exception cref="StorageIOException">The page is page 0, the file header, which is never allocated or freed.</exception>
    /// <remarks>
    /// The free is not journaled: the page is rewritten as <see cref="PageType.Reclaimed"/> and written
    /// back at once, outside any storage transaction. A crash before the next checkpoint therefore
    /// rebuilds the page from its journal records, as it stood before the free. Storage
    /// transactions free pages through the storage's record operations, which are journaled.
    /// </remarks>
    internal unsafe void FreePage(PageId pageId)
    {
        ThrowIfHeaderPage(pageId);
        WroteOutsideJournal?.Invoke((long)pageId);

        // Stamp the page as free on disk so the free-space map can be rebuilt from
        // page headers when the file is reopened, then return it to the map.
        using (var handle = _bufferPool.Pin(pageId, _stream))
        {
            handle.BeginWrite(handle);
            var page = handle.Page;
            new Span<byte>(page.Pointer, Page.Size).Clear();
            page.Id = (long)pageId;
            page.Type = PageType.Reclaimed;
            handle.MarkDirty();
        }

        _bufferPool.Evict(pageId, _stream);
        _freeSpaceMap.Free(pageId);
    }

    /// <summary>
    /// Pins an allocated page the caller rewrites completely, without reading its current
    /// bytes from the stream (see <see cref="StorageBufferPool.PinForOverwrite"/>).
    /// </summary>
    /// <param name="pageId">The allocated page to pin.</param>
    /// <returns>A handle on the pinned page; its content is undefined until the caller writes it.</returns>
    internal StoragePageHandle PinForOverwrite(PageId pageId)
    {
        ThrowIfHeaderPage(pageId);

        if (!_freeSpaceMap.IsAllocated(pageId))
        {
            throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PageNotAllocated, (long)pageId));
        }

        var handle = _bufferPool.PinForOverwrite(pageId, _stream);
        try
        {
            handle.BeginWrite(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads the owner of a data page whose allocation the caller already holds stable.
    /// </summary>
    /// <remarks>
    /// A writer registering undo reads a resident frame without consulting the free-space
    /// map or allocating a handle. If the frame was evicted, <see cref="GetPage"/> checks
    /// allocation before reloading it. This read cannot establish whether a stale
    /// location still belongs to a record. Backing handle failures propagate to the caller.
    /// </remarks>
    /// <param name="pageId">The allocated page to inspect.</param>
    /// <returns>The physical owner stored in the page header.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The page offset is outside the stream address range.</exception>
    /// <exception cref="StorageIOException">The page is not an allocated data page, the stream
    /// ends inside the page, or every buffer frame is pinned.</exception>
    /// <exception cref="StorageCorruptionException">The page or its recovery records fail validation.</exception>
    /// <exception cref="StorageFormatException">A recovered view encounters an unsupported journal frame.</exception>
    /// <exception cref="StorageTransactionException">Nested mutable scopes cross threads during the read.</exception>
    /// <exception cref="StorageOfflineException">Reload needs a dirty page written back and the
    /// storage or journal is offline or goes offline flushing the journal.</exception>
    /// <exception cref="System.IO.IOException">The backing handle fails during reload or eviction.</exception>
    /// <exception cref="NotSupportedException">The backing handle does not support the required operation.</exception>
    /// <exception cref="ObjectDisposedException">The pool or backing handle has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The recovered view's read was canceled.</exception>
    /// <exception cref="ThreadInterruptedException">The thread was interrupted while waiting.</exception>
    public ulong GetPageOwner(PageId pageId)
    {
        ThrowIfHeaderPage(pageId);
        ArgumentOutOfRangeException.ThrowIfNegative(pageId.Value, nameof(pageId));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageId.Value, long.MaxValue / Page.Size - 1, nameof(pageId));
        if (_bufferPool.PinIfResident(pageId) is { } frame)
        {
            try { return ReadDataOwner(pageId, frame); }
            finally { _bufferPool.Unpin(frame); }
        }

        using var handle = GetPage(pageId);
        return ReadDataOwner(pageId, handle.Entry);
    }

    private static ulong ReadDataOwner(PageId pageId, StorageBufferPool.BufferEntry frame)
    {
        while (true)
        {
            long sequence = frame.BeginRead();
            var type = frame.Page.Type;
            ulong owner = frame.Page.OwnerId;
            if (!frame.IsUnchangedSince(sequence)) { continue; }
            if (type != PageType.Data)
            {
                throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PageNotAllocated, (long)pageId));
            }
            return owner;
        }
    }

    /// <summary>
    /// Retrieves a page by its identifier. The page is loaded from the buffer pool
    /// if cached, or read from the storage stream if not.
    /// </summary>
    /// <param name="pageId">The identifier of the page to retrieve.</param>
    /// <returns>A handle to the page, pinned in the buffer pool.</returns>
    /// <exception cref="StorageIOException">
    /// The page is not allocated, or it is page 0, the file header, which never enters the buffer pool.
    /// </exception>
    public StoragePageHandle GetPage(PageId pageId)
    {
        CheckAllocated(pageId);
        return _bufferPool.Pin(pageId, _stream);
    }

    /// <summary>
    /// Runs a synchronous reader under a page pin, without allocating a handle for a cached page.
    /// </summary>
    /// <remarks>
    /// As with <see cref="GetPage"/>, the caller holds the structure's read latch or otherwise
    /// excludes changes to the page. The pin ends when the reader returns or throws.
    /// </remarks>
    /// <typeparam name="TState">The reader's state, which can live on the stack.</typeparam>
    /// <param name="pageId">The allocated page to inspect.</param>
    /// <param name="state">The reader's input and result.</param>
    /// <param name="reader">Reads the page body without changing it.</param>
    /// <exception cref="ArgumentNullException">The reader is null.</exception>
    /// <exception cref="StorageIOException">The page is unallocated or is the file header.</exception>
    public void ReadPage<TState>(PageId pageId, ref TState state, StoragePageReader<TState> reader)
        where TState : allows ref struct
    {
        ArgumentNullException.ThrowIfNull(reader);
        CheckAllocated(pageId);
        if (_bufferPool.PinIfResident(pageId) is { } frame)
        {
            try { reader(frame.Page.AsBodySpan(), ref state); }
            finally { _bufferPool.Unpin(frame); }
            return;
        }

        using var handle = _bufferPool.Pin(pageId, _stream);
        reader(handle.Page.AsBodySpan(), ref state);
    }

    private void CheckAllocated(PageId pageId)
    {
        ThrowIfHeaderPage(pageId);

        if (!_freeSpaceMap.IsAllocated(pageId))
        {
            throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PageNotAllocated, (long)pageId));
        }
    }

    /// <summary>
    /// Pins a page a reader found through a reference it captured earlier, when the page is still
    /// allocated. Unlike <see cref="GetPage"/>, a page that is not allocated returns <c>false</c>
    /// instead of throwing, so the reader never has to tell "freed" apart from a failed read by the
    /// exception (#1342).
    /// </summary>
    /// <remarks>
    /// The allocation check and the pin are not atomic: the page can be freed, and even reallocated,
    /// after the check. The caller therefore checks the pinned page's type and owner before it reads
    /// it. The one alternative, catching the "not allocated" failure and checking the map again, reads
    /// a page that was freed and reallocated in between as an error.
    /// </remarks>
    /// <param name="pageId">The page to pin.</param>
    /// <param name="handle">The pinned page when the method returns <c>true</c>.</param>
    /// <returns><c>true</c> when the page is allocated and pinned; <c>false</c> when it is not allocated.</returns>
    /// <exception cref="StorageIOException">
    /// The page is page 0, the file header, which never enters the buffer pool; the stream ended inside
    /// the page; or every buffer-pool frame is pinned.
    /// </exception>
    /// <exception cref="StorageCorruptionException">The page failed its checksum.</exception>
    internal bool TryGetPage(PageId pageId, [NotNullWhen(true)] out StoragePageHandle? handle)
    {
        ThrowIfHeaderPage(pageId);

        if (!_freeSpaceMap.IsAllocated(pageId))
        {
            handle = null;
            return false;
        }

        handle = _bufferPool.Pin(pageId, _stream);
        return true;
    }

    // Writers use the generation from the same map hold that checks allocation;
    // a second allocation check before the pin would neither close the race nor
    // strengthen the transaction-lock recheck that follows it.
    internal bool TryGetPage(PageId pageId, [NotNullWhen(true)] out StoragePageHandle? handle, out long generation)
    {
        ThrowIfHeaderPage(pageId);

        if (!_freeSpaceMap.TryGetAllocationGeneration(pageId, out generation))
        {
            handle = null;
            return false;
        }

        handle = _bufferPool.Pin(pageId, _stream);
        return true;
    }

    private static void ThrowIfHeaderPage(PageId pageId)
    {
        if ((long)pageId == 0L)
        {
            throw new StorageIOException(
                ErrorMessages.PageManagerThrowIfHeaderPageStorageIO);
        }
    }

    /// <summary>
    /// Flushes a specific dirty page to the underlying storage stream.
    /// </summary>
    /// <param name="pageId">The identifier of the page to flush.</param>
    public void FlushPage(PageId pageId)
    {
        _bufferPool.FlushPage(pageId, _stream);
    }

    /// <summary>
    /// Flushes a specific dirty page to the underlying storage stream asynchronously.
    /// </summary>
    /// <param name="pageId">The identifier of the page to flush.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task representing the asynchronous flush operation.</returns>
    public ValueTask FlushPageAsync(PageId pageId, CancellationToken cancellationToken = default)
    {
        FlushPage(pageId);
        return default;
    }

    /// <summary>
    /// Flushes all dirty pages to the underlying storage stream.
    /// </summary>
    public void FlushAll()
    {
        _bufferPool.FlushAll(_stream);
    }

    /// <summary>
    /// Flushes all dirty pages to the underlying storage stream asynchronously.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A task representing the asynchronous flush operation.</returns>
    public ValueTask FlushAllAsync(CancellationToken cancellationToken = default)
    {
        FlushAll();
        return default;
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Storage.StoragePageManager value)
        {
            _ = value;
        }
    }
}
