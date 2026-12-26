using System;
using System.Collections;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Storage;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// A depth-first iterator that enumerates the live <see cref="StorageUnit"/> records across
/// the data pages of a storage file, or — when obtained for an owner
/// (<see cref="Storage.GetUnitIterator(ulong)"/>) — across only that owner's record chain.
/// </summary>
/// <remarks>
/// The iterator pins at most one page at a time; disposing it releases that pin. The pin is not a
/// latch: a slot deleted or reverted and a page freed while the scan runs are skipped, and a page
/// the scan cannot read (a failed checksum, a malformed page, an I/O error) fails it (#1342). A
/// read overlapping an in-place write or rollback retries against the frame's sequence, so
/// the scan returns only a confirmed private copy (D1, #1365).
/// <para>
/// A scan opened with a <see cref="StorageUnitFilter"/> reads a confirmed copy of each record's first
/// bytes and copies the whole record only when the filter admits it.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StorageUnitIterator")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.StorageUnitIterator.DebugView))]
public sealed unsafe class StorageUnitIterator : IEnumerator<StorageUnit>
{
    /// <summary>
    /// The most first bytes a filter can ask for: each step copies them to the stack.
    /// </summary>
    internal const int MaxPrefixLength = 256;

    private const int overlapped = -2;

    private readonly StoragePageManager _pageManager;
    private readonly StorageFreeSpaceMap _freeSpaceMap;
    private readonly long _pageCount;
    private readonly long[]? _ownerPages;
    private readonly ulong _ownerId;
    private readonly StorageUnitFilter? _filter;
    private readonly int _prefixLength;
    private long _pagePosition;
    private int _currentSlotIndex;
    private long _pagesVisited;
    private StorageUnit _current;
    private StoragePageHandle? _currentHandle;

    internal StorageUnitIterator(StoragePageManager pageManager, StorageFreeSpaceMap freeSpaceMap)
    {
        _pageManager = pageManager;
        _freeSpaceMap = freeSpaceMap;
        _pageCount = pageManager.PageCount;
        _pagePosition = 1; // Start after header (page 0)
        _currentSlotIndex = -1;
    }

    internal StorageUnitIterator(
        StoragePageManager pageManager,
        StorageFreeSpaceMap freeSpaceMap,
        long[] ownerPages,
        ulong ownerId)
    {
        _pageManager = pageManager;
        _freeSpaceMap = freeSpaceMap;
        _ownerPages = ownerPages;
        _ownerId = ownerId;
        _pageCount = ownerPages.Length;
        _pagePosition = 0;
        _currentSlotIndex = -1;
    }

    internal StorageUnitIterator(
        StoragePageManager pageManager,
        StorageFreeSpaceMap freeSpaceMap,
        long[] ownerPages,
        ulong ownerId,
        int prefixLength,
        StorageUnitFilter filter)
        : this(pageManager, freeSpaceMap, ownerPages, ownerId)
    {
        _prefixLength = prefixLength;
        _filter = filter;
    }

    /// <summary>
    /// Gets the number of pages this iterator has pinned so far — the scan-cost
    /// observable per-owner iteration exists to shrink (test observability).
    /// </summary>
    internal long PagesVisited => _pagesVisited;

    /// <summary>
    /// Gets the unit at the current position.
    /// </summary>
    /// <remarks>
    /// The default unit before the first <see cref="MoveNext"/> and after the scan is exhausted.
    /// </remarks>
    public StorageUnit Current => _current;

    /// <inheritdoc />
    object IEnumerator.Current => _current;

    /// <summary>
    /// Attempts to advance to the next storage unit.
    /// </summary>
    /// <param name="unit">When this method returns <c>true</c>, contains the next unit; otherwise, the default unit.</param>
    /// <returns><c>true</c> if the iterator advanced to a valid unit; otherwise, <c>false</c>.</returns>
    public bool Next(out StorageUnit unit)
    {
        if (MoveNext())
        {
            unit = _current;
            return true;
        }

        unit = default;
        return false;
    }

    /// <summary>
    /// Advances to the next live unit, pinning the page that holds it.
    /// </summary>
    /// <returns><c>true</c> if the iterator advanced to a valid unit; otherwise, <c>false</c>.</returns>
    public bool MoveNext()
    {
        while (_pagePosition < _pageCount)
        {
            long pageId = _ownerPages is null ? _pagePosition : _ownerPages[_pagePosition];

            if (!_freeSpaceMap.IsAllocated((PageId)pageId))
            {
                _currentHandle?.Dispose();
                _currentHandle = null;
                AdvancePage();
                continue;
            }

            if (_currentHandle == null)
            {
                // The page can be freed between the check above and the pin. A page found
                // freed is skipped like one the check skips; one freed, or reallocated, after
                // the pin's own check is pinned and fails the type and owner check below. Every
                // read failure (a failed checksum, a short read, a full pool) fails the scan (#1342).
                if (!_pageManager.TryGetPage((PageId)pageId, out _currentHandle))
                {
                    AdvancePage();
                    continue;
                }

                _pagesVisited++;
            }

            if (TryReadNextSlot((PageId)pageId, _currentHandle))
            {
                return true;
            }

            _currentHandle.Dispose();
            _currentHandle = null;
            AdvancePage();
        }

        _currentHandle?.Dispose();
        _currentHandle = null;
        _current = default;
        return false;
    }

    /// <summary>
    /// Returns the iterator to its start, releasing the page it pins.
    /// </summary>
    public void Reset()
    {
        _currentHandle?.Dispose();
        _currentHandle = null;
        _pagePosition = _ownerPages is null ? 1 : 0;
        _currentSlotIndex = -1;
        _pagesVisited = 0;
        _current = default;
    }

    /// <summary>
    /// Releases the page the iterator pins.
    /// </summary>
    public void Dispose()
    {
        _currentHandle?.Dispose();
        _currentHandle = null;
    }

    private void AdvancePage()
    {
        _pagePosition++;
        _currentSlotIndex = -1;
    }

    /// <summary>
    /// Moves to the next slot of the pinned page that holds a record, when the page is still one
    /// of the scan's; false when the page has no further record for it.
    /// </summary>
    /// <remarks>
    /// Forward writes and rollback can rewrite the page while the scan stands on it. Each
    /// attempt confirms its private copy against the frame's sequence and retries an overlapping
    /// write; partial mutations cannot publish a missing record or false damage (D1, #1365).
    /// </remarks>
    private bool TryReadNextSlot(PageId pageId, StoragePageHandle handle)
    {
        var entry = handle.Entry;
        while (true)
        {
            long restore = entry.BeginRead();
            try
            {
                int slotIndex = FindNextSlot(handle.Page, entry, restore, out byte[] data);
                if (slotIndex == overlapped || !entry.IsUnchangedSince(restore))
                {
                    continue;
                }

                if (slotIndex < 0)
                {
                    return false;
                }

                _currentSlotIndex = slotIndex;
                _current = new StorageUnit(pageId, slotIndex, data);
                return true;
            }
            catch (StorageCorruptionException) when (!entry.IsUnchangedSince(restore))
            {
            }
        }
    }

    /// <summary>
    /// One attempt of <see cref="TryReadNextSlot"/>: the index of the next slot after the current
    /// one that holds a record the filter admits, with a copy of it, -1 when the page has no such
    /// slot, or <see cref="overlapped"/> when a write reached the page while the filter's bytes
    /// were read.
    /// </summary>
    private int FindNextSlot(Page page, StorageBufferPool.BufferEntry entry, long restore, out byte[] data)
    {
        data = [];

        // An owner-scoped scan verifies membership under the pin: a page freed and reallocated
        // after the snapshot was taken no longer matches and is skipped rather than misread.
        if (page.Type != PageType.Data || (_ownerPages is not null && page.OwnerId != _ownerId))
        {
            return -1;
        }

        // The pin holds no latch, so a writer can delete a slot or revert the page to fewer slots
        // between any two reads here. TryReadSlot checks and copies one snapshot of the slot entry
        // against the live slot count, and reads a slot that stopped holding a record as one to
        // skip, not as an error (#1342).
        var slotted = new SlottedPage(page);
        Span<byte> prefix = stackalloc byte[_prefixLength];
        for (int slotIndex = _currentSlotIndex + 1; slotIndex < slotted.SlotCount; slotIndex++)
        {
            if (_filter is not null)
            {
                if (!slotted.TryReadSlotPrefix(slotIndex, prefix, out int length))
                {
                    continue;
                }

                // The filter sees confirmed bytes only, so its refusal is final and the scan moves
                // on: a write that overlaps a later slot does not offer the record again.
                if (!entry.IsUnchangedSince(restore))
                {
                    return overlapped;
                }

                if (!_filter(prefix[..length]))
                {
                    _currentSlotIndex = slotIndex;
                    continue;
                }
            }

            if (slotted.TryReadSlot(slotIndex, out data))
            {
                return slotIndex;
            }
        }

        return -1;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Storage.StorageUnitIterator _target;

        public DebugView(global::Assimalign.Cohesion.Database.Storage.StorageUnitIterator value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Storage.StorageUnit Current => _target.Current;
    }
}
