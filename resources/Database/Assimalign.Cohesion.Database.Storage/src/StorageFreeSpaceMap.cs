using System;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Tracks which pages in a storage file are allocated versus free using an in-memory
/// free list. New pages are appended; freed pages are recycled in first-freed order.
/// It performs no I/O: page I/O is the responsibility of <see cref="StoragePageManager"/>.
/// </summary>
/// <remarks>
/// <para>
/// Open rebuilds the map from page headers after journal replay. Both a committed
/// release and an allocation without a commit recover as <see cref="PageType.Reclaimed"/>
/// and return to the free list.
/// </para>
/// <para>
/// Every change is serialized by one lock. Allocation and page releases run on different
/// threads, and an unsynchronized allocator can hand the same page to two transactions.
/// <see cref="IsAllocated"/>, which every page read by id asks first, takes no lock: it reads
/// one bit that each change sets or clears while it holds the lock.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("StorageFreeSpaceMap")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.StorageFreeSpaceMap.DebugView))]
public sealed class StorageFreeSpaceMap
{
    private readonly object _sync = new();
    private readonly Queue<long> _freeQueue = new();
    private readonly HashSet<long> _freeSet = new();
    // Retain generations across reuse while a bracket can hold an earlier lookup.
    // Storage resets these at quiescence under its transaction lock (#1273).
    private readonly Dictionary<long, long> _freeGenerations = new();
    private long _nextPageId;
    // One bit per page id, set while the page is allocated. An id below _nextPageId that has no
    // bit and is not in _freeSet is reserved. Written under _sync only and read without it.
    // Growth copies the words into a longer array and publishes that one, so an array a reader
    // still holds stops changing and answers for the moment it was replaced.
    private ulong[] _allocated = new ulong[64];

    internal StorageFreeSpaceMap()
    {
        _nextPageId = 0;
    }

    /// <summary>
    /// Invoked with a page each time <see cref="Free"/> puts it on the free list, on the freeing
    /// thread, once the map's lock is released: the instant another allocation can take the
    /// page. This assembly's tests use it to allocate at that instant.
    /// </summary>
    /// <remarks>
    /// The freeing caller may hold storage locks (a commit releases its pages under the storage's
    /// transaction lock), so a handler must not wait on another thread that takes them.
    /// </remarks>
    internal Action<PageId>? Freed;

    /// <summary>
    /// Gets the total number of pages tracked by this free space map.
    /// </summary>
    public long TotalPageCount
    {
        get
        {
            lock (_sync)
            {
                return _nextPageId;
            }
        }
    }

    /// <summary>
    /// Gets the number of pages currently marked as free.
    /// </summary>
    public long FreePageCount
    {
        get
        {
            lock (_sync)
            {
                return _freeSet.Count;
            }
        }
    }

    /// <summary>
    /// Allocates the next available free page identifier.
    /// </summary>
    /// <returns>The identifier of the newly allocated page.</returns>
    public PageId Allocate() => Allocate(publish: true);

    internal PageId Reserve() => Allocate(publish: false);

    internal void Publish(PageId pageId)
    {
        long id = (long)pageId;

        lock (_sync)
        {
            if (id < _nextPageId && !_freeSet.Contains(id))
            {
                SetLocked(id, allocated: true);
            }
        }
    }

    private PageId Allocate(bool publish)
    {
        lock (_sync)
        {
            while (_freeQueue.Count > 0)
            {
                long recycled = _freeQueue.Dequeue();

                // Entries may be stale when MarkAllocated reclaimed the id during reopen.
                if (_freeSet.Remove(recycled))
                {
                    if (publish) { SetLocked(recycled, allocated: true); }
                    return (PageId)recycled;
                }
            }

            long allocated = _nextPageId++;
            if (publish) { SetLocked(allocated, allocated: true); }
            return (PageId)allocated;
        }
    }

    /// <summary>
    /// Marks the specified page as free, making it available for future allocation.
    /// </summary>
    /// <param name="pageId">The identifier of the page to free.</param>
    /// <exception cref="StorageIOException">The page was never allocated.</exception>
    public void Free(PageId pageId)
    {
        long id = (long)pageId;
        bool added;

        lock (_sync)
        {
            if (id < 0 || id >= _nextPageId)
            {
                throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageFreeSpaceMapFreeStorageIO, id));
            }

            added = _freeSet.Add(id);
            if (added)
            {
                SetLocked(id, allocated: false);
                _freeGenerations[id] = _freeGenerations.GetValueOrDefault(id) + 1;
                _freeQueue.Enqueue(id);
            }
        }

        if (added)
        {
            Freed?.Invoke(pageId);
        }
    }

    /// <summary>
    /// Determines whether the specified page is currently allocated.
    /// </summary>
    /// <param name="pageId">The identifier of the page to check.</param>
    /// <returns><c>true</c> if the page is allocated; otherwise, <c>false</c>.</returns>
    /// <remarks>
    /// The answer held at one moment during the call. Another thread can free the page, or
    /// take it again, before the caller acts on it.
    /// </remarks>
    public bool IsAllocated(PageId pageId)
    {
        long id = (long)pageId;
        ulong[] words = Volatile.Read(ref _allocated);

        // A negative id is past every array as an unsigned word index.
        ulong word = (ulong)id >> 6;
        return word < (ulong)words.Length && (Volatile.Read(ref words[word]) & (1UL << (int)id)) != 0;
    }

    /// <summary>Captures an allocated page's free generation before a writer pins it.</summary>
    internal bool TryGetAllocationGeneration(PageId pageId, out long generation)
    {
        long id = (long)pageId;
        lock (_sync)
        {
            generation = _freeGenerations.GetValueOrDefault(id);
            return IsAllocated(pageId);
        }
    }

    /// <summary>
    /// Confirms the allocation a writer observed still exists. Storage calls this under
    /// its transaction lock, which also guards page releases and write-lock grants.
    /// </summary>
    internal bool IsAllocationCurrent(PageId pageId, long generation)
    {
        long id = (long)pageId;
        lock (_sync)
        {
            return IsAllocated(pageId)
                && _freeGenerations.GetValueOrDefault(id) == generation;
        }
    }

    // Only Storage's transaction-lock holder may reset, with no active bracket.
    internal void ResetFreeGenerations()
    {
        lock (_sync)
        {
            _freeGenerations.Clear();
        }
    }

    private void SetLocked(long id, bool allocated)
    {
        long word = id >> 6;
        if (word >= _allocated.Length)
        {
            var longer = new ulong[Math.Max(word + 1, 2L * _allocated.Length)];
            _allocated.CopyTo(longer, 0);
            Volatile.Write(ref _allocated, longer);
        }

        ulong bit = 1UL << (int)id;
        ulong current = _allocated[word];
        Volatile.Write(ref _allocated[word], allocated ? current | bit : current & ~bit);
    }

    // The ids it passes over read as allocated.
    private void ExtendLocked(long id)
    {
        while (_nextPageId <= id)
        {
            SetLocked(_nextPageId++, allocated: true);
        }
    }

    /// <summary>
    /// Marks a page as already allocated during storage initialization.
    /// This advances the internal page counter without adding to the free list.
    /// </summary>
    /// <param name="pageId">The page to mark as allocated.</param>
    internal void MarkAllocated(PageId pageId)
    {
        long id = (long)pageId;

        lock (_sync)
        {
            ExtendLocked(id);
            if (_freeSet.Remove(id))
            {
                SetLocked(id, allocated: true);
            }
        }
    }

    /// <summary>
    /// Marks a page as free during storage initialization (a page whose header is
    /// stamped <see cref="PageType.Reclaimed"/> on disk).
    /// </summary>
    /// <param name="pageId">The page to mark as free.</param>
    internal void MarkFree(PageId pageId)
    {
        long id = (long)pageId;

        lock (_sync)
        {
            ExtendLocked(id);
            if (_freeSet.Add(id))
            {
                SetLocked(id, allocated: false);

                // Opening has no active transactions: generation zero is sufficient.
                _freeQueue.Enqueue(id);
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Storage.StorageFreeSpaceMap value)
        {
            _ = value;
        }
    }
}
