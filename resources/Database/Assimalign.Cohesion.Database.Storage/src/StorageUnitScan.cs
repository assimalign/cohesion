using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// A forward scan of an owner's data pages in page and slot order. The scan lends each record
/// until the next move or disposal.
/// </summary>
/// <remarks>
/// Each page is a confirmed copy from one moment. Changes after that copy do not alter the
/// remaining records of that page. A scan holds no page pin between records. The caller owns
/// version visibility and must keep any resources referenced by the records available.
/// Use the scan serially and finish reading a record before advancing or disposing the scan.
/// Use <see cref="StorageUnitIterator"/> for independently owned records.
/// </remarks>
[DebuggerDisplay("StorageUnitScan, page {PageId}, slot {SlotIndex}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class StorageUnitScan : IDisposable
{
    private readonly Storage _storage;
    private readonly long[] _pages;
    private readonly ulong _ownerId;
    private readonly int _prefixLength;
    private readonly StorageUnitFilter? _filter;
    private readonly CancellationToken _cancellationToken;
    private byte[]? _buffer;
    private int _nextPage;
    private int _slotCount;

    internal StorageUnitScan(Storage storage, long[] pages, ulong ownerId, int prefixLength,
        StorageUnitFilter? filter, CancellationToken cancellationToken)
    {
        _storage = storage;
        _pages = pages;
        _ownerId = ownerId;
        _prefixLength = prefixLength;
        _filter = filter;
        _cancellationToken = cancellationToken;
        _buffer = pages.Length == 0 ? [] : ArrayPool<byte>.Shared.Rent(Page.Size);
    }

    /// <summary>
    /// Gets the current record. These bytes are valid only until the next move or disposal.
    /// </summary>
    public ReadOnlyMemory<byte> Current { get; private set; }

    /// <summary>
    /// Gets the page holding the current record.
    /// </summary>
    public PageId PageId { get; private set; }

    /// <summary>
    /// Gets the zero-based index of the current record's slot.
    /// </summary>
    public int SlotIndex { get; private set; } = -1;

    /// <summary>
    /// Gets the number of pages pinned so far, including those skipped after checking the header.
    /// </summary>
    public long PagesVisited { get; private set; }

    /// <summary>
    /// Advances to the next live record admitted by the filter, releasing the page pin before
    /// calling the filter or returning.
    /// </summary>
    /// <returns>True if there is a current record.</returns>
    /// <exception cref="ObjectDisposedException">The scan has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The scan was cancelled.</exception>
    /// <exception cref="StorageCorruptionException">A page or slot is malformed.</exception>
    /// <exception cref="StorageIOException">A page could not be read.</exception>
    public unsafe bool MoveNext()
    {
        var buffer = _buffer;
        ObjectDisposedException.ThrowIf(buffer is null, this);
        while (true)
        {
            while (++SlotIndex < _slotCount)
            {
                if ((SlotIndex & 255) == 255) { _cancellationToken.ThrowIfCancellationRequested(); }
                PageSlot slot;
                fixed (byte* pointer = buffer)
                {
                    if (!new SlottedPage(pointer).TryFindRecord(SlotIndex, out slot)) { continue; }
                }
                if (_filter is not null &&
                    !_filter(buffer.AsSpan(slot.Offset, Math.Min(_prefixLength, slot.Length))))
                {
                    continue;
                }

                Current = buffer.AsMemory(slot.Offset, slot.Length);
                return true;
            }

            SlotIndex = -1;
            _slotCount = 0;
            if (_nextPage == _pages.Length)
            {
                Current = default;
                PageId = default;
                return false;
            }

            _cancellationToken.ThrowIfCancellationRequested();
            PageId = (PageId)_pages[_nextPage];
            _slotCount = ReadPage(PageId, buffer);
            _nextPage++;
        }
    }

    /// <summary>
    /// Returns the rented buffer, invalidating the current record.
    /// </summary>
    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        Current = default;
        if (buffer is { Length: > 0 }) { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private int ReadPage(PageId id, byte[] buffer)
    {
        if (!_storage.FreeSpaceMap.IsAllocated(id)) { return 0; }
        var pool = _storage.BufferPool;
        if (pool.PinIfResident(id) is { } entry)
        {
            try { return CopyPage(entry, buffer); }
            finally { pool.Unpin(entry); }
        }

        if (!_storage.PageManager.TryGetPage(id, out var handle)) { return 0; }
        using (handle) { return CopyPage(handle.Entry, buffer); }
    }

    private int CopyPage(StorageBufferPool.BufferEntry entry, byte[] buffer)
    {
        PagesVisited++;
        while (true)
        {
            long sequence = entry.BeginRead();
            var page = entry.Page;
            int count = page.Type == PageType.Data && page.OwnerId == _ownerId
                ? new SlottedPage(page).CopyForScan(buffer) : 0;
            if (entry.IsUnchangedSince(sequence)) { return count; }
            _cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class DebugView
    {
        private readonly StorageUnitScan _scan;

        public DebugView(StorageUnitScan scan) => _scan = scan;

        public PageId PageId => _scan.PageId;
        public int SlotIndex => _scan.SlotIndex;
        public long PagesVisited => _scan.PagesVisited;
    }
}
