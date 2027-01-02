using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Storage.Internal;

using Assimalign.Cohesion.Database.Storage.Units;

/// <summary>
/// A bounded clock cache over pinned-heap page buffers. Cached pins own only frame-local
/// state; mapping changes and admission use the pool monitor, never while doing page I/O.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("StorageBufferPool")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool.DebugView))]
internal sealed unsafe class StorageBufferPool : IDisposable
{
    private readonly ConcurrentDictionary<long, BufferEntry> _entries = new();
    private readonly LinkedList<long> _accessOrder = new(); // clock hand = First
    private readonly Stack<BufferEntry> _recycled = new();
    private LinkedListNode<long>? _clockHand;
    // The only checkpoint walks the same list without moving the eviction hand.
    private LinkedListNode<long>? _checkpointCursor;
    private long _checkpoint;
    private bool _checkpointActive;
    private const int checkpointBatchPages = 32;
    private const int scanBatchPages = 128;
    private readonly Dictionary<long, LoadOperation?> _loads = new();
    private readonly object _syncRoot = new();
    // Flushes serialize with maintenance. Cold reads/evictions never take this gate.
    private readonly object _flushGate = new();
    private readonly object _extensionGate = new();
    private readonly object[] _pageIo = CreateIoGates();
    private readonly HashSet<BufferEntry> _invariantScratch = new(ReferenceEqualityComparer.Instance);
    private int _dirtyPageCount;
    private int _capacity;
    private int _loadingFrames;
    private int _activeIo;
    private bool _maintenance;
    private bool _disposed;
    private long _writeBackWaits;
    private const int flushBatchPages = 16;

    internal int DirtyPageCount => Volatile.Read(ref _dirtyPageCount);
    internal Action<long>? WriteAheadGate;
    internal Action? WriteGuard;
    internal bool IsReadOnly { get; set; }
    internal Action<long, long>? WriteBackAudit;
    internal Action? FlushCopyHalfway;
    internal Action? IoCleanupStarting;
    internal string StorageName { get; set; } = string.Empty;
    internal long WriteBackWaits => Interlocked.Read(ref _writeBackWaits);

    internal StorageBufferPool(int capacity)
    {
        ValidateCapacity(capacity);
        _capacity = capacity;
    }

    public int Capacity => Volatile.Read(ref _capacity);
    public int Count { get { lock (_syncRoot) { return _accessOrder.Count; } } }

    private static void ValidateCapacity(int capacity)
    {
        if (capacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), ErrorMessages.BufferPoolValidateCapacityFailure);
        }
    }

    private static object[] CreateIoGates()
    {
        var gates = new object[128];
        for (int i = 0; i < gates.Length; i++) { gates[i] = new object(); }
        return gates;
    }

    private object IoGate(long id) => _pageIo[(int)((ulong)id % (uint)_pageIo.Length)];

    public StoragePageHandle Pin(PageId pageId, StorageStream stream) => PinCore(pageId, stream, overwrite: false);
    internal StoragePageHandle PinForOverwrite(PageId pageId, StorageStream stream) => PinCore(pageId, stream, overwrite: true);

    private StoragePageHandle PinCore(PageId pageId, StorageStream stream, bool overwrite)
    {
        long id = (long)pageId;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (TryPin(id, out var hit)) { return new StoragePageHandle(pageId, hit!, this); }
        while (true)
        {
            LoadOperation? waiting = null;
            BufferEntry? frame = null;
            long? victim = null;
            lock (_syncRoot)
            {
                WaitForAdmissionLocked();
                if (TryPin(id, out hit)) { return new StoragePageHandle(pageId, hit!, this); }
                if (_loads.TryGetValue(id, out waiting))
                {
                    // Uncontended faults need only dictionary membership. Allocate a
                    // completion on the first waiter, never reuse it across flights.
                    if (waiting is null) { _loads[id] = waiting = new LoadOperation(); }
                    waiting.PrepareWait();
                    Interlocked.Increment(ref _writeBackWaits);
                }
                else if (_entries.TryGetValue(id, out _))
                {
                    WaitForIoLocked(); // this page is reserved for eviction
                    continue;
                }
                else
                {
                    if (_accessOrder.Count + _loadingFrames < _capacity)
                    {
                        frame = TakeEntryLocked();
                        _loadingFrames++;
                    }
                    else
                    {
                        frame = ReserveVictimLocked();
                        if (frame is null) { WaitForIoLocked(); continue; }
                        victim = frame.ResidentId;
                    }
                    _loads.Add(id, null);
                    _activeIo++;
                }
            }
            if (waiting is not null) { waiting.Wait(overwrite); continue; }

            bool ownsLoadingFrame = victim is null;
            bool published = false;
            Exception? readFailure = null;
            try
            {
                if (victim is long oldId)
                {
                    WriteVictim(stream, oldId, frame!);
                    lock (_syncRoot)
                    {
                        DetachLocked(oldId, frame!);
                        _loadingFrames++;
                        ownsLoadingFrame = true;
                        Monitor.PulseAll(_syncRoot);
                    }
                }
                try { LoadPage(stream, pageId, frame!, overwrite); }
                // Only an incoming read failure belongs to readers of this page.
                // Victim/WAL failures and another thread's interrupt require retry.
                catch (Exception failure) when (failure is not ThreadInterruptedException)
                {
                    if (!overwrite) { readFailure = failure; }
                    throw;
                }
                lock (_syncRoot)
                {
                    frame!.ResidentId = id;
                    frame.Referenced = 1;
                    frame.WriteInProgress = false;
                    frame.ClockNode.Value = id;
                    frame.Node = frame.ClockNode;
                    _accessOrder.AddLast(frame.Node);
                    _entries[id] = frame;
                    frame.PublishPin();
                    _loadingFrames--;
                    ownsLoadingFrame = false;
                    CompleteLoadLocked(id, null);
                    published = true;
                    AssertInvariantsLocked();
                }
                return new StoragePageHandle(pageId, frame!, this);
            }
            catch (Exception)
            {
                if (published) { throw; }
                EnterCleanup(out var interruption);
                try
                {
                    if (ownsLoadingFrame) { _loadingFrames--; RecycleLocked(frame!); }
                    else if (victim is not null)
                    {
                        frame!.WriteInProgress = false;
                        frame.AllowPins(); // failed write leaves the old dirty mapping intact
                    }
                    CompleteLoadLocked(id, readFailure);
                    AssertInvariantsLocked();
                }
                finally { ExitCleanup(interruption); }
                throw;
            }
        }
    }

    private bool TryPin(long id, out BufferEntry? entry)
    {
        if (_entries.TryGetValue(id, out entry) && TryPinEntry(id, entry))
        {
            return true;
        }
        entry = null;
        return false;
    }

    private bool TryPinEntry(long id, BufferEntry entry)
    {
        if (entry.TryPin())
        {
            // A lookup may have raced a complete eviction and reuse of this same object.
            if (Volatile.Read(ref entry.ResidentId) == id)
            {
                Volatile.Write(ref entry.Referenced, 1);
                AssertFrameLocked(id, entry);
                return true;
            }
            entry.ReleasePin();
        }
        return false;
    }

    private void LoadPage(StorageStream stream, PageId pageId, BufferEntry frame, bool overwrite)
    {
        lock (IoGate((long)pageId))
        {
            if (!overwrite && (long)pageId * Page.Size < stream.Length)
            {
                bool verifyingChecksum = false;
                try
                {
                    stream.ReadPage(pageId, frame.Buffer);
                    if (!IsReadOnly) { StorageEventSource.Log.CountPageRead(); }
                    verifyingChecksum = true;
                    PageChecksum.Verify(frame.Buffer, pageId);
                    verifyingChecksum = false;
                    _ = frame.Page.GetValidatedBodySize(pageId);
                }
                catch
                {
                    if (verifyingChecksum) { StorageEventSource.Log.PageChecksumFailed(this, pageId); }
                    throw;
                }
            }
            else { Array.Clear(frame.Buffer); }
        }
    }

    private void CompleteLoadLocked(long id, Exception? failure)
    {
        _loads.Remove(id, out var operation);
        _activeIo--;
        operation?.Complete(failure);
        Monitor.PulseAll(_syncRoot);
    }

    // The caller releases the returned frame with Unpin or transfers the pin to a handle.
    internal BufferEntry? PinIfResident(PageId pageId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        return TryPin((long)pageId, out var entry) ? entry : null;
    }

    public bool TryGet(PageId pageId, out StoragePageHandle? handle)
    {
        if (PinIfResident(pageId) is { } entry)
        {
            handle = new StoragePageHandle(pageId, entry, this);
            return true;
        }
        handle = null;
        return false;
    }

    public void Unpin(PageId pageId)
    {
        if (_entries.TryGetValue((long)pageId, out var entry)) { Unpin(entry); }
    }

    internal void Unpin(BufferEntry entry)
    {
        if (Volatile.Read(ref _disposed)) { return; }
        AssertResidentLocked(entry);
        if (!entry.ReleasePin()) { FailOverReleaseLocked(entry); }
    }

    // Two bounded revolutions: clear a reference on the first encounter, then claim
    // an unpinned frame atomically. Hits never move the shared clock hand.
    private BufferEntry? ReserveVictimLocked()
    {
        bool writing = _loadingFrames > 0;
        int count = _accessOrder.Count;
        for (int step = 0; step < count * 2; step++)
        {
            var node = _clockHand ?? _accessOrder.First!;
            _clockHand = node.Next ?? _accessOrder.First;
            var entry = _entries[node.Value];
            if (entry.WriteInProgress) { writing = true; continue; }
            if (entry.PinCount != 0) { continue; }
            if (Interlocked.Exchange(ref entry.Referenced, 0) != 0 && step < count) { continue; }
            if (!entry.TryReserve()) { continue; }
            entry.WriteInProgress = true;
            return entry;
        }
        if (writing) { return null; }
        StorageEventSource.Log.BufferPoolExhausted(this, _capacity);
        throw new StorageIOException(ErrorMessages.PoolReserveVictimLockedStorageIO);
    }

    private void WaitForIoLocked()
    {
        Interlocked.Increment(ref _writeBackWaits);
        Monitor.Wait(_syncRoot);
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void WaitForAdmissionLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (_maintenance)
        {
            Monitor.Wait(_syncRoot);
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    public void Evict(PageId pageId, StorageStream stream)
    {
        long id = (long)pageId;
        BufferEntry entry;
        lock (_syncRoot)
        {
            while (true)
            {
                WaitForAdmissionLocked();
                if (_loads.ContainsKey(id)) { WaitForIoLocked(); continue; }
                if (!_entries.TryGetValue(id, out entry!)) { return; }
                if (entry.WriteInProgress) { WaitForIoLocked(); continue; }
                if (!entry.TryReserve()) { throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageBufferPoolEvictStorageIO, id)); }
                entry.WriteInProgress = true;
                _activeIo++;
                break;
            }
        }
        bool removed = false;
        try
        {
            WriteVictim(stream, id, entry);
            lock (_syncRoot) { DetachLocked(id, entry); RecycleLocked(entry); removed = true; }
        }
        finally
        {
            EnterCleanup(out var interruption);
            try
            {
                if (!removed) { entry.WriteInProgress = false; entry.AllowPins(); }
                _activeIo--;
                Monitor.PulseAll(_syncRoot);
                AssertInvariantsLocked();
            }
            finally { ExitCleanup(interruption); }
        }
    }

    internal void Resize(int capacity, StorageStream stream)
    {
        ValidateCapacity(capacity);
        int previous = 0;
        lock (_flushGate)
        {
            var victims = new List<BufferEntry>();
            bool admissionClosed = false, drainingFinished = false;
            try
            {
                lock (_syncRoot)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _maintenance = true;
                    admissionClosed = true;
                    while (_activeIo != 0) { Monitor.Wait(_syncRoot); }
                    previous = _capacity;
                    int pinned = 0;
                    foreach (var entry in _entries.Values) { if (entry.PinCount > 0) { pinned++; } }
                    if (pinned > capacity)
                    {
                        throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageBufferPoolResizeStorageIO, capacity, pinned));
                    }
                    int needed = Math.Max(0, _accessOrder.Count - capacity);
                    // Reserve the entire shrink before releasing mapping ownership.
                    while (victims.Count < needed)
                    {
                        var victim = ReserveVictimLocked();
                        if (victim is not null) { victims.Add(victim); }
                        else { throw new StorageIOException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StorageBufferPoolResizeStorageIO, capacity, _accessOrder.Count - victims.Count)); }
                    }
                    drainingFinished = true;
                }
                foreach (var entry in victims)
                {
                    long id = entry.ResidentId;
                    WriteVictim(stream, id, entry);
                    lock (_syncRoot) { DetachLocked(id, entry); RecycleLocked(entry); }
                }
                lock (_syncRoot) { Volatile.Write(ref _capacity, capacity); }
            }
            finally
            {
                if (admissionClosed)
                {
                    EnterCleanup(out var interruption);
                    try
                    {
                        if (drainingFinished) { Volatile.Write(ref _capacity, Math.Max(capacity, _accessOrder.Count)); }
                        foreach (var entry in victims)
                        {
                            if (!entry.IsRecycled) { entry.WriteInProgress = false; entry.AllowPins(); }
                        }
                        while (_recycled.Count > _capacity - _accessOrder.Count) { _recycled.Pop(); }
                        _maintenance = false;
                        Monitor.PulseAll(_syncRoot);
                        AssertInvariantsLocked();
                    }
                    finally { ExitCleanup(interruption); }
                }
            }
        }
        if (previous != capacity) { StorageEventSource.Log.BufferPoolResized(this, previous, capacity); }
    }

    private void WriteVictim(StorageStream stream, long id, BufferEntry entry)
    {
        if (!entry.IsDirty) { return; }
        byte[] image = ArrayPool<byte>.Shared.Rent(Page.Size);
        try
        {
            lock (IoGate(id))
            {
                WriteGuard?.Invoke();
                long checkpoint = Volatile.Read(ref _checkpoint);
                long version = Volatile.Read(ref entry.Version);
                entry.Buffer.AsSpan().CopyTo(image);
                long lsn = WriteImage(stream, (PageId)id, entry, image, version, checkpoint);
                StorageEventSource.Log.CountForegroundPageWrite();
                StorageEventSource.Log.DirtyPageEvicted(this, (PageId)id, lsn);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(image); }
    }

    // Called with no bracket active under the journal append gate. In particular
    // do not wait for an eviction, a write-back or a mapping change here.
    internal void BeginCheckpoint()
    {
        Interlocked.Increment(ref _checkpoint);
        Volatile.Write(ref _checkpointActive, true);
    }

    internal void EndCheckpoint() => Volatile.Write(ref _checkpointActive, false);

    // A mapping that disappears before the hand reaches it has completed its
    // eviction write. New mappings enter at the tail, clean or dirty since BEGIN.
    // Bounding the walk by its initial count thus covers every page owed, even if
    // a busy allocator never stops admitting pages.
    internal bool WriteCheckpoint(StorageStream stream, Func<bool>? shouldStop = null, Action? flushPortion = null)
    {
        long checkpoint = Volatile.Read(ref _checkpoint);
        int remaining;
        lock (_syncRoot)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _checkpointCursor = _accessOrder.First;
            remaining = _accessOrder.Count;
        }

        if (DirtyPageCount == 0) { return shouldStop?.Invoke() != true; }
        // Leave victims available to cold readers even in a small pool.
        int maximum = Math.Clamp(Capacity / 8, 1, checkpointBatchPages);
        var batch = new (BufferEntry Entry, byte[]? Image, long Version)[maximum];
        int written = 0;
        try
        {
            while (remaining > 0 && DirtyPageCount != 0)
            {
                if (shouldStop?.Invoke() == true) { return false; }
                lock (_flushGate)
                {
                    written += WriteCheckpointBatch(stream, checkpoint, batch, ref remaining);
                }
                if (flushPortion is not null && written >= 4 * 1024 * 1024 / Page.Size)
                {
                    if (shouldStop?.Invoke() == true) { return false; }
                    flushPortion();
                    written = 0;
                }
            }
            return shouldStop?.Invoke() != true;
        }
        finally
        {
            foreach (var page in batch)
            {
                if (page.Image is not null) { ArrayPool<byte>.Shared.Return(page.Image); }
            }
        }
    }

    private int WriteCheckpointBatch(StorageStream stream, long checkpoint,
        (BufferEntry Entry, byte[]? Image, long Version)[] batch, ref int remaining)
    {
        int count = 0;
        try
        {
            lock (_syncRoot)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                int stop = Math.Max(0, remaining - scanBatchPages);
                while (remaining > stop && count < batch.Length)
                {
                    if (_checkpointCursor is not { } node) { remaining = 0; break; }
                    var entry = _entries[node.Value];
                    if (entry.DirtyBefore(checkpoint))
                    {
                        if (entry.WriteInProgress)
                        {
                            // Do not skip an eviction that could still fail. Detach
                            // advances the cursor on success. On failure retry here.
                            if (count > 0) { break; }
                            WaitForIoLocked();
                            continue;
                        }
                        entry.WriteInProgress = true;
                        batch[count++].Entry = entry;
                    }
                    _checkpointCursor = node.Next;
                    remaining--;
                }
            }

            long highest = 0;
            for (int i = 0; i < count; i++)
            {
                ref var page = ref batch[i];
                byte[] image = page.Image ??= ArrayPool<byte>.Shared.Rent(Page.Size);
                page.Version = page.Entry.CopyForCheckpoint(image);
                highest = Math.Max(highest, ImageLsn(image));
            }

            // No mapping monitor, frame lock or I/O stripe spans the WAL flush.
            if (highest > 0) { WriteAheadGate?.Invoke(highest); }
            for (int i = 0; i < count; i++)
            {
                ref var page = ref batch[i];
                long id = page.Entry.ResidentId;
                lock (IoGate(id))
                {
                    WriteImage(stream, (PageId)id, page.Entry, page.Image!, page.Version, checkpoint, journalFlushed: true);
                }
            }
            return count;
        }
        finally
        {
            if (count > 0)
            {
                EnterCleanup(out var interruption);
                try
                {
                    for (int i = 0; i < count; i++) { batch[i].Entry.WriteInProgress = false; }
                    Monitor.PulseAll(_syncRoot);
                }
                finally { ExitCleanup(interruption); }
            }
        }
    }

    public void FlushAll(StorageStream stream)
    {
        lock (_flushGate)
        {
            while (true)
            {
                int written = FlushSnapshot(stream, SnapshotDirty(int.MaxValue, false), false, confirmReadPins: true);
                if (DirtyPageCount == 0) { break; }
                // Retry newer versions after I/O, but refuse if every remaining
                // image was skipped.
                if (written == 0) { throw new StorageIOException(ErrorMessages.PinnedDirtyPages); }
            }
            stream.Flush();
        }
    }

    private List<KeyValuePair<long, BufferEntry>>? SnapshotDirty(int maximum, bool skipPinned)
    {
        WriteGuard?.Invoke();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        int count = DirtyPageCount;
        if (count == 0) { return null; }
        // A paced pass must not park all mapping changes for a sparse scan.
        // The concurrent map supplies candidates. FlushEntry rechecks the binding.
        List<KeyValuePair<long, BufferEntry>>? dirty = null;
        foreach (var pair in _entries)
        {
            if (pair.Value.IsDirty && (!skipPinned || pair.Value.PinCount == 0))
            {
                (dirty ??= new List<KeyValuePair<long, BufferEntry>>(Math.Min(count, maximum))).Add(pair);
                if (dirty.Count == maximum) { break; }
            }
        }
        return dirty;
    }

    private int FlushSnapshot(StorageStream stream, List<KeyValuePair<long, BufferEntry>>? dirty, bool skipPinned, bool confirmReadPins = false)
    {
        if (dirty is null) { return 0; }
        byte[] image = ArrayPool<byte>.Shared.Rent(Page.Size);
        int written = 0;
        try
        {
            for (int index = 0; index < dirty.Count; index++)
            {
                var pair = dirty[index];
                if (FlushEntry(stream, pair.Key, pair.Value, image, skipPinned)
                    || (confirmReadPins && FlushReadPinnedEntry(stream, pair.Key, pair.Value, image))) { written++; }
                if ((index + 1) % flushBatchPages == 0 && index + 1 < dirty.Count) { Thread.Yield(); }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(image); }
        lock (_syncRoot) { AssertInvariantsLocked(); }
        return written;
    }

    private bool FlushEntry(StorageStream stream, long id, BufferEntry expected, byte[] image, bool skipPinned)
    {
        long version, checkpoint;
        lock (_syncRoot)
        {
            while (true)
            {
                if (!_entries.TryGetValue(id, out var entry) || !ReferenceEquals(entry, expected) ||
                    !entry.IsDirty || (skipPinned && entry.PinCount != 0)) { return false; }
                if (entry.WriteInProgress) { WaitForIoLocked(); continue; }
                if (!entry.TryReserve()) { return false; }
                try
                {
                    checkpoint = Volatile.Read(ref _checkpoint);
                    version = Volatile.Read(ref entry.Version);
                    CopyImage(entry, image);
                    entry.WriteInProgress = true;
                }
                finally { entry.AllowPins(); }
                break;
            }
        }
        try
        {
            lock (IoGate(id)) { WriteImage(stream, (PageId)id, expected, image, version, checkpoint); }
            return true;
        }
        finally
        {
            EnterCleanup(out var interruption);
            try
            {
                expected.WriteInProgress = false;
                Monitor.PulseAll(_syncRoot);
                AssertFrameLocked(id, expected);
            }
            finally { ExitCleanup(interruption); }
        }
    }

    // Full flushes also need stable read-pinned pages. Keep an extra pin and
    // an I/O lease, and confirm the private
    // copy through D1. Mutable bytes qualify only for the serialized owning scope.
    private bool FlushReadPinnedEntry(StorageStream stream, long id, BufferEntry expected, byte[] image)
    {
        lock (_syncRoot)
        {
            if (!_entries.TryGetValue(id, out var entry) || !ReferenceEquals(entry, expected)
                || !entry.IsDirty || entry.WriteInProgress || !TryPinEntry(id, entry)) { return false; }
            entry.WriteInProgress = true;
        }
        try
        {
            while (true)
            {
                if (!expected.TryBeginRead(out long sequence)) { return false; }
                long checkpoint = Volatile.Read(ref _checkpoint);
                long version = Volatile.Read(ref expected.Version);
                CopyImage(expected, image);
                if (!expected.IsUnchangedSince(sequence) || version != Volatile.Read(ref expected.Version)) { continue; }
                lock (IoGate(id)) { WriteImage(stream, (PageId)id, expected, image, version, checkpoint); }
                return true;
            }
        }
        finally
        {
            EnterCleanup(out var interruption);
            try
            {
                expected.WriteInProgress = false;
                expected.ReleasePin();
                Monitor.PulseAll(_syncRoot);
                AssertFrameLocked(id, expected);
            }
            finally { ExitCleanup(interruption); }
        }
    }

    private void CopyImage(BufferEntry entry, byte[] image)
    {
        if (FlushCopyHalfway is null) { entry.Buffer.AsSpan().CopyTo(image); }
        else
        {
            entry.Buffer.AsSpan(0, Page.Size / 2).CopyTo(image);
            FlushCopyHalfway();
            entry.Buffer.AsSpan(Page.Size / 2).CopyTo(image.AsSpan(Page.Size / 2));
        }
    }

    internal void FlushPage(PageId pageId, StorageStream stream)
    {
        lock (_flushGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            if (_entries.TryGetValue((long)pageId, out var entry))
            {
                byte[] image = ArrayPool<byte>.Shared.Rent(Page.Size);
                try { FlushEntry(stream, (long)pageId, entry, image, false); }
                finally { ArrayPool<byte>.Shared.Return(image); }
            }
        }
    }

    internal int FlushSome(StorageStream stream, int maxPages)
    {
        if (maxPages <= 0) { return 0; }
        lock (_flushGate) { return FlushSnapshot(stream, SnapshotDirty(maxPages, true), true); }
    }

    internal bool TryReadStored(PageId pageId, StorageStream stream, byte[] destination)
    {
        object gate = IoGate((long)pageId);
        // The write-back audit reads its own previous physical image reentrantly.
        // That read belongs to its parent's admission, even during maintenance.
        bool nested = Monitor.IsEntered(gate);
        if (!nested) { BeginIo(); }
        try
        {
            lock (gate)
            {
                if (((long)pageId + 1) * Page.Size > stream.Length) { return false; }
                stream.ReadPage(pageId, destination);
                return true;
            }
        }
        finally { if (!nested) { EndIo(); } }
    }

    internal void EnsureLength(StorageStream stream, long requiredLength)
    {
        BeginIo();
        try
        {
            lock (_extensionGate)
            {
                if (stream.Length < requiredLength) { WriteGuard?.Invoke(); stream.SetLength(requiredLength); }
            }
        }
        finally { EndIo(); }
    }

    private void BeginIo() { lock (_syncRoot) { WaitForAdmissionLocked(); _activeIo++; } }
    private void EndIo()
    {
        EnterCleanup(out var interruption);
        try { _activeIo--; Monitor.PulseAll(_syncRoot); }
        finally { ExitCleanup(interruption); }
    }

    // Resource release must finish even if Monitor.Enter observes an interrupt.
    // Re-raise it only after bookkeeping and reservations have been released.
    private void EnterCleanup(out ThreadInterruptedException? interruption)
    {
        IoCleanupStarting?.Invoke();
        interruption = null;
        while (true)
        {
            try { Monitor.Enter(_syncRoot); return; }
            catch (ThreadInterruptedException failure) { interruption ??= failure; }
        }
    }

    private void ExitCleanup(ThreadInterruptedException? interruption)
    {
        Monitor.Exit(_syncRoot);
        if (interruption is not null) { ExceptionDispatchInfo.Capture(interruption).Throw(); }
    }

    internal void CheckInvariants() { lock (_syncRoot) { CheckInvariantsLocked(); } }

    public void Dispose()
    {
        lock (_flushGate)
        {
            lock (_syncRoot)
            {
                _maintenance = true;
                try
                {
                    while (_activeIo != 0) { Monitor.Wait(_syncRoot); }
                    Volatile.Write(ref _disposed, true);
                    _entries.Clear();
                    _accessOrder.Clear();
                    _clockHand = null;
                    _checkpointCursor = null;
                    _recycled.Clear();
                }
                finally
                {
                    _maintenance = false;
                    Monitor.PulseAll(_syncRoot);
                }
            }
        }
    }

    private BufferEntry TakeEntryLocked()
    {
        BufferEntry entry = _recycled.Count == 0
            ? new BufferEntry(GC.AllocateArray<byte>(Page.Size, pinned: true), this)
            : _recycled.Pop();
        entry.IsRecycled = false;
        entry.WriteInProgress = true;
        entry.MarkClean(Volatile.Read(ref entry.Version));
        entry.ReserveNew();
        return entry;
    }

    private void DetachLocked(long id, BufferEntry entry)
    {
        if (entry.Node is not null)
        {
            if (ReferenceEquals(_clockHand, entry.Node))
            {
                _clockHand = entry.Node.Next ?? _accessOrder.First;
                if (ReferenceEquals(_clockHand, entry.Node)) { _clockHand = null; }
            }
            if (ReferenceEquals(_checkpointCursor, entry.Node)) { _checkpointCursor = entry.Node.Next; }
            _accessOrder.Remove(entry.Node);
            entry.Node = null;
        }
        _entries.TryRemove(id, out _);
    }

    private void RecycleLocked(BufferEntry entry)
    {
        entry.MarkClean(Volatile.Read(ref entry.Version));
        entry.WriteInProgress = false;
        entry.IsRecycled = true;
        entry.Node = null;
        entry.ReserveNew();
        _recycled.Push(entry);
    }

    [global::System.Diagnostics.DebuggerDisplay("LoadOperation")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool.LoadOperation.DebugView))]
    private sealed class LoadOperation
    {
        private TaskCompletionSource? _completion;
        private ExceptionDispatchInfo? _failure;
        internal void PrepareWait() => _completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Wait(bool overwrite)
        {
            _completion!.Task.GetAwaiter().GetResult();
            if (!overwrite) { _failure?.Throw(); }
        }
        internal void Complete(Exception? failure)
        {
            if (failure is not null) { _failure = ExceptionDispatchInfo.Capture(failure); }
            _completion?.SetResult();
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool.LoadOperation value)
            {
                _ = value;
            }
        }
    }

    private static long ImageLsn(byte[] imageBytes)
    {
        fixed (byte* image = imageBytes) { return new Page(image).Lsn; }
    }

    private long WriteImage(StorageStream stream, PageId pageId, BufferEntry entry, byte[] imageBytes,
        long version, long checkpoint, bool journalFlushed = false)
    {
        WriteGuard?.Invoke();
        long pageLsn = ImageLsn(imageBytes);
        WriteBackAudit?.Invoke((long)pageId, pageLsn);

        if (!journalFlushed && pageLsn > 0)
        {
            WriteAheadGate?.Invoke(pageLsn);
        }

        PageChecksum.Stamp(imageBytes.AsSpan(0, Page.Size));
        stream.WritePage(pageId, imageBytes);
        StorageEventSource.Log.CountPageWrite();
        entry.MarkClean(version, checkpoint);
        return pageLsn;
    }

    // The per-operation checks below are debug-only; the structural check they share
    // (CheckInvariantsLocked) is compiled into every configuration.
    //
    // The full walk is O(resident pages), so it runs only where the pool's structure
    // changes: a pin miss (which may evict and recycle), an explicit eviction, a flush. A pin
    // hit or an unpin changes frame-local pin/reference state, and checks just that
    // frame. Running the walk on every access made Debug runs of the 100,000-row cascade
    // test spend about 77% of their time in it (#1240), 99.7% of it on hits and unpins.

    [Conditional("DEBUG")]
    private void AssertInvariantsLocked() => CheckInvariantsLocked();

    /// <summary>
    /// Checks the one frame a pin hit or an unpin changed: resident under its page, owning
    /// its node of the access list, not recycled, and with a non-negative pin count.
    /// </summary>
    [Conditional("DEBUG")]
    private void AssertFrameLocked(long id, BufferEntry entry)
    {
        lock (_syncRoot)
        {
            if (Volatile.Read(ref _disposed)) { return; }
            if (entry.PinCount < 0)
            {
                FailInvariantLocked($"page {id} has pin count {entry.PinCount}");
            }

            if (entry.IsRecycled)
            {
                FailInvariantLocked($"page {id} is resident but its entry is marked recycled");
            }

            if (!_entries.TryGetValue(id, out var resident) || !ReferenceEquals(resident, entry))
            {
                FailInvariantLocked($"page {id} is not resident under its entry");
            }

            if (entry.Node is null || !ReferenceEquals(entry.Node.List, _accessOrder) || entry.Node.Value != id)
            {
                FailInvariantLocked($"page {id} does not own a node of the access list keyed by its id");
            }
        }
    }

    [Conditional("DEBUG")]
    private void AssertResidentLocked(BufferEntry entry)
    {
        lock (_syncRoot)
        {
            if (Volatile.Read(ref _disposed)) { return; }
            if (entry.IsRecycled || entry.Node is null || !_entries.TryGetValue(entry.Node.Value, out var resident) || !ReferenceEquals(resident, entry))
            {
                FailInvariantLocked("a handle released a pin on an entry that is no longer resident (recycled while pinned)");
            }
        }
    }

    [Conditional("DEBUG")]
    private static void FailOverReleaseLocked(BufferEntry entry)
    {
        FailInvariantLocked($"page {entry.Node?.Value} was unpinned more times than it was pinned");
    }

    private static void FailInvariantLocked(string violation)
    {
        throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BufferPoolFailInvariantLockedFailure, violation));
    }

    private void CheckInvariantsLocked()
    {
        if (_entries.Count + _loadingFrames > _capacity)
        {
            FailInvariantLocked($"{_entries.Count} resident pages exceed the capacity of {_capacity}");
        }

        if (_accessOrder.Count != _entries.Count)
        {
            FailInvariantLocked($"the access list holds {_accessOrder.Count} nodes for {_entries.Count} resident pages");
        }

        var resident = _invariantScratch;
        resident.Clear();

        try
        {
            foreach (var (id, entry) in _entries)
            {
                if (entry.PinCount < 0)
                {
                    FailInvariantLocked($"page {id} has pin count {entry.PinCount}");
                }

                if (entry.IsRecycled)
                {
                    FailInvariantLocked($"page {id} is resident but its entry is marked recycled");
                }

                if (!resident.Add(entry))
                {
                    FailInvariantLocked($"page {id} shares its entry with another resident page");
                }

                if (entry.Node is null || !ReferenceEquals(entry.Node.List, _accessOrder) || entry.Node.Value != id)
                {
                    FailInvariantLocked($"page {id} does not own a node of the access list keyed by its id");
                }
            }

            for (var node = _accessOrder.First; node is not null; node = node.Next)
            {
                if (!_entries.TryGetValue(node.Value, out var entry) || !ReferenceEquals(entry.Node, node))
                {
                    FailInvariantLocked($"the access list holds a node for page {node.Value} that no resident entry owns");
                }
            }

            foreach (var entry in _recycled)
            {
                if (!entry.IsRecycled || entry.PinCount != 0 || entry.WriteInProgress || entry.Node is not null)
                {
                    FailInvariantLocked("a recycled entry is still pinned, attached to the access list, or not marked recycled");
                }

                if (resident.Contains(entry))
                {
                    FailInvariantLocked("a recycled entry is still resident");
                }
            }
        }
        finally
        {
            resident.Clear();
        }
    }

    /// <summary>
    /// Holds a page buffer and the associated page metadata.
    /// </summary>
    [global::System.Diagnostics.DebuggerDisplay("BufferEntry")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool.BufferEntry.DebugView))]
    internal sealed unsafe class BufferEntry
    {
        public readonly byte[] Buffer;
        public readonly Page Page;
        private const long unavailable = 1L << 32;
        private long _pins = unavailable;
        public int PinCount
        {
            get => unchecked((int)Volatile.Read(ref _pins));
            set => Interlocked.Exchange(ref _pins, (Volatile.Read(ref _pins) & unavailable) | (uint)value);
        }
        internal long ResidentId;
        internal int Referenced;
        internal bool TryPin()
        {
            long state = Volatile.Read(ref _pins);
            while ((state & unavailable) == 0)
            {
                long observed = Interlocked.CompareExchange(ref _pins, state + 1, state);
                if (observed == state) { return true; }
                state = observed;
            }
            return false;
        }
        internal bool ReleasePin()
        {
            long state = Volatile.Read(ref _pins);
            while (unchecked((int)state) > 0)
            {
                long observed = Interlocked.CompareExchange(ref _pins, state - 1, state);
                if (observed == state) { return true; }
                state = observed;
            }
            return false;
        }
        internal bool TryReserve() => Interlocked.CompareExchange(ref _pins, unavailable, 0) == 0;
        internal void ReserveNew() => Volatile.Write(ref _pins, unavailable);
        internal void PublishPin() => Volatile.Write(ref _pins, 1);
        internal void AllowPins() => Volatile.Write(ref _pins, 0);
        public bool IsRecycled;
        // Protected by the pool monitor. A flush or eviction owns frame I/O until
        // its finally releases the lease; pins may still read or dirty its live bytes.
        public bool WriteInProgress;
        internal readonly LinkedListNode<long> ClockNode = new(0);
        public LinkedListNode<long>? Node;

        // MarkDirty advances the version under the frame monitor. The entry
        // is dirty while it is ahead of the version the last write-back copied.
        public long Version;
        private long _cleanVersion;
        private long _dirtySince;
        private byte[]? _beforeWrite;
        private long _beforeWriteVersion;
        // The clock node belongs to this frame for its entire lifetime, even
        // while detached. Reuse its stable identity for the frame monitor so
        // a new frame needs no separate lock allocation. Its links and value
        // are still accessed only under the pool's mapping monitor.
        private object DirtySync => ClockNode;
        private readonly StorageBufferPool _pool;

        // Even when stable, odd while a mutable handle or rollback can change the
        // live bytes. Private to this frame: no process-wide work counter.
        private long _restoreSequence;
        private object? _writer;
        private int _writerThread;
        private int _writeDepth;
        // Only the owning writer reads this while updating a record-space hint.
        internal bool HasNestedWriter => _writeDepth > 1;
        internal bool HasWriter => Volatile.Read(ref _writeDepth) > 0;
        private int _writeEpoch;
        private StoragePageHandle.MutableScopeOwner? _mutableScopes;
        internal bool HasMutableScopes => Volatile.Read(ref _mutableScopes) is not null;
        private int _restoring;
        private int _restoreEpoch;
        // Allocated only if a bracket completes while a mutable handle is still
        // pinned. Its eventual disposal must not release a later writer's epoch.
        private Dictionary<int, int>? _retiredEpochs;

        // Test rendezvous when an unlatched reader must wait for this frame's writer.
        internal Action? ReadWaitStarted { get; set; }
        internal Action? ReadCopied { get; set; }
        internal Action? OwnReadAccepted { get; set; }

        public BufferEntry(byte[] buffer, StorageBufferPool pool)
        {
            // A pinned-object-heap array never moves, so its address is stable for the
            // array's whole lifetime; the entry (and every handle on it) keeps it alive.
            _pool = pool;
            Buffer = buffer;
            Page = new Page((byte*)Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0));
        }

        public bool IsDirty => Volatile.Read(ref Version) != Volatile.Read(ref _cleanVersion);

        public void MarkDirty()
        {
            if (_pool.IsReadOnly) { throw new NotSupportedException(ErrorMessages.RecoveredViewReadOnly); }
            // Pool -> entry is the only lock order. Dirtying never enters the pool monitor.
            lock (DirtySync)
            {
                if (!IsDirty)
                {
                    Volatile.Write(ref _dirtySince, Volatile.Read(ref _pool._checkpoint));
                    Interlocked.Increment(ref _pool._dirtyPageCount);
                }
                Interlocked.Increment(ref Version);
            }
        }

        internal bool DirtyBefore(long checkpoint) => IsDirty && Volatile.Read(ref _dirtySince) < checkpoint;

        // Cached pins can arrive during a checkpoint. Serialize the copy with
        // mutable scope boundaries, without waiting for the scope to end. While
        // the writer owns the bytes, only the pre-scope copy is safe to read.
        internal long CopyForCheckpoint(byte[] image)
        {
            lock (DirtySync)
            {
                RetireCompletedWriter();
                if (_beforeWrite is not null)
                {
                    _beforeWrite.AsSpan(0, Page.Size).CopyTo(image);
                    return _beforeWriteVersion;
                }
                if (_writer is not null && !CanReadOwnWrite())
                {
                    // A mutable scope already open at BEGIN cannot be a bracket.
                    // Refuse an untracked raw mutation instead of guessing its state.
                    throw new StorageIOException(ErrorMessages.PinnedDirtyPages);
                }
                Buffer.AsSpan().CopyTo(image);
                return Version;
            }
        }

        public void MarkClean(long version, long checkpoint = 0)
        {
            lock (DirtySync)
            {
                bool dirty = IsDirty;
                Volatile.Write(ref _cleanVersion, version);
                if (!IsDirty)
                {
                    if (dirty) { Interlocked.Decrement(ref _pool._dirtyPageCount); }
                }
                else
                {
                    // The copy covered the page at the BEGIN preceding the copy.
                    // A flush that straddles BEGIN can still owe that checkpoint.
                    Volatile.Write(ref _dirtySince, checkpoint);
                }
            }
        }

        /// <summary>
        /// Starts a private-copy read, confirmed with IsUnchangedSince. Both forward
        /// writes and rollback use PostgreSQL's change-count protocol
        /// (src/include/utils/backend_status.h:101-116,181-238); no code copied.
        /// </summary>
        public long BeginRead()
        {
            long sequence = Volatile.Read(ref _restoreSequence);
            return (sequence & 1) == 0 ? sequence : WaitForWriter();
        }

        // A space search can choose a different page rather than wait for a writer
        // that acquired ownership after its transaction-lock check.
        internal bool TryBeginRead(out long sequence)
        {
            sequence = Volatile.Read(ref _restoreSequence);
            if ((sequence & 1) == 0) { return true; }
            lock (DirtySync)
            {
                RetireCompletedWriter();
                sequence = Volatile.Read(ref _restoreSequence);
                return (sequence & 1) == 0 || (_restoring == 0 && CanReadOwnWrite());
            }
        }

        /// <summary>
        /// Returns whether no write boundary ran since <paramref name="sequence"/> was read
        /// (<see cref="BeginRead"/>): every load the read made before this call happened before the
        /// sequence is read again, so a read this confirms saw one state of the page.
        /// </summary>
        public bool IsUnchangedSince(long sequence)
        {
            ReadCopied?.Invoke();
            Volatile.ReadBarrier();
            return Volatile.Read(ref _restoreSequence) == sequence;
        }

        internal int BeginWrite(object owner) => BeginWriteCore(owner, restoring: false);
        internal void InvalidateReadPermission() => Interlocked.Add(ref _restoreSequence, 2);

        internal StoragePageHandle.MutableScopeOwner RegisterMutableScope(StoragePageHandle handle)
        {
            lock (DirtySync)
            {
                var owner = new StoragePageHandle.MutableScopeOwner(handle, _mutableScopes);
                Volatile.Write(ref _mutableScopes, owner);
                return owner;
            }
        }

        internal StoragePageHandle.MutableScopeOwner? FindMutableScope(StoragePageHandle handle)
        {
            lock (DirtySync)
            {
                for (var owner = _mutableScopes; owner is not null; owner = owner.Next)
                {
                    if (owner.Matches(handle)) { return owner; }
                }
                return null;
            }
        }

        private void RemoveMutableScopeLocked(StoragePageHandle handle)
        {
            StoragePageHandle.MutableScopeOwner? previous = null;
            for (var owner = _mutableScopes; owner is not null; owner = owner.Next)
            {
                if (owner.Matches(handle))
                {
                    if (previous is null) { Volatile.Write(ref _mutableScopes, owner.Next); }
                    else { previous.Next = owner.Next; }
                    owner.Next = null;
                    return;
                }
                previous = owner;
            }
        }

        private int BeginWriteCore(object owner, bool restoring)
        {
            lock (DirtySync)
            {
                RetireCompletedWriter();
                while (_writer is not null && !ReferenceEquals(_writer, owner))
                {
                    Monitor.Wait(DirtySync);
                    RetireCompletedWriter();
                }
                if (!restoring && _writer is not null && _writerThread != Environment.CurrentManagedThreadId)
                {
                    throw new StorageTransactionException(ErrorMessages.MixedThreadMutableScopes);
                }
                // No bracket crosses BEGIN. An old dirty page can therefore be
                // captured at this boundary, even for a long-lived writable pin
                // or a new allocation about to clear a previously freed frame.
                if (_writer is null && Volatile.Read(ref _pool._checkpointActive)
                    && DirtyBefore(Volatile.Read(ref _pool._checkpoint)))
                {
                    _beforeWrite = ArrayPool<byte>.Shared.Rent(Page.Size);
                    Buffer.AsSpan().CopyTo(_beforeWrite);
                    _beforeWriteVersion = Version;
                }
                // Exclude own-thread reads before publishing the restore boundary.
                if (restoring) { Volatile.Write(ref _restoring, 1); }
                if (_writer is null)
                {
                    do { _writeEpoch = unchecked(_writeEpoch + 1); }
                    while (_writeEpoch == 0 || (_retiredEpochs?.ContainsKey(_writeEpoch) ?? false));
                    _writer = owner;
                    _writerThread = Environment.CurrentManagedThreadId;
                    Interlocked.Increment(ref _restoreSequence);
                }
                else
                {
                    // Keep it odd, but invalidate an own-thread read across a
                    // nested write as well as a read across the outer scope.
                    Interlocked.Add(ref _restoreSequence, 2);
                }
                _writeDepth++;
                return _writeEpoch;
            }
        }

        internal void AdoptWriter(int epoch, object previousOwner, object owner)
        {
            lock (DirtySync)
            {
                if (_writeEpoch == epoch && ReferenceEquals(_writer, previousOwner)) { _writer = owner; }
            }
        }

        // A sole handle can move to a serialized continuation. Its next Page access
        // transfers own-read permission before exposing writable memory. Nested scopes
        // must stay on one thread; otherwise an older scope could accept a torn copy.
        internal void AccessWriter(int epoch)
        {
            int thread = Environment.CurrentManagedThreadId;
            if (Volatile.Read(ref _writerThread) == thread) { return; }
            lock (DirtySync)
            {
                if (_writer is null || epoch != _writeEpoch) { return; }
                if (_writeDepth != 1 || _restoring != 0)
                {
                    throw new StorageTransactionException(ErrorMessages.MixedThreadMutableScopes);
                }
                Volatile.Write(ref _writerThread, thread);
                Interlocked.Add(ref _restoreSequence, 2);
            }
        }

        internal void EndWrite(int epoch, StoragePageHandle? handle = null)
        {
            lock (DirtySync)
            {
                // Registration belongs to this handle's release, under the same
                // monitor acquisition. Read-pin disposal adds no writer lock.
                if (handle is not null) { RemoveMutableScopeLocked(handle); }
                if (_writer is not null && epoch == _writeEpoch)
                {
                    if (--_writeDepth == 0) { FinishWriter(); }
                    else { Interlocked.Add(ref _restoreSequence, 2); }
                }
                else if (_retiredEpochs is not null && _retiredEpochs.TryGetValue(epoch, out int count))
                {
                    if (count == 1) { _retiredEpochs.Remove(epoch); }
                    else { _retiredEpochs[epoch] = count - 1; }
                }
            }
        }

        public void BeginRestore(object? owner = null)
        {
            _restoreEpoch = BeginWriteCore(owner ?? this, restoring: true);
        }

        public void EndRestore()
        {
            lock (DirtySync)
            {
                Volatile.Write(ref _restoring, 0);
                EndWrite(_restoreEpoch);
            }
        }

        private void RetireCompletedWriter()
        {
            if (_writer is StorageTransaction transaction && !transaction.IsActive)
            {
                (_retiredEpochs ??= new())[_writeEpoch] = _writeDepth;
                FinishWriter();
            }
        }

        private void FinishWriter()
        {
            if (_beforeWrite is not null)
            {
                ArrayPool<byte>.Shared.Return(_beforeWrite);
                _beforeWrite = null;
            }
            _writeDepth = 0;
            _writer = null;
            Volatile.Write(ref _writerThread, 0);
            Interlocked.Increment(ref _restoreSequence);
            Monitor.PulseAll(DirtySync);
        }

        private long WaitForWriter()
        {
            var spinner = new SpinWait();
            bool observed = false;
            while (true)
            {
                lock (DirtySync) { RetireCompletedWriter(); }
                // Capture before permission: a restore starting after the check
                // must invalidate this copy, never supply it with a newer token.
                long sequence = Volatile.Read(ref _restoreSequence);
                if ((sequence & 1) == 0) { return sequence; }
                if (Volatile.Read(ref _restoring) == 0 && CanReadOwnWrite())
                {
                    OwnReadAccepted?.Invoke();
                    return sequence;
                }
                if (!observed)
                {
                    ReadWaitStarted?.Invoke();
                    observed = true;
                }
                spinner.SpinOnce();
            }
        }

        private bool CanReadOwnWrite()
        {
            // Raw handle permission belongs to its current scope, never to a
            // physical thread that a suspended or transferred handle used earlier.
            bool rawScope = false;
            lock (DirtySync)
            {
                for (var owner = _mutableScopes; owner is not null; owner = owner.Next)
                {
                    if (owner.IsEpoch(_writeEpoch)) { rawScope = true; break; }
                }
            }
            bool writerThread = Volatile.Read(ref _writerThread) == Environment.CurrentManagedThreadId;
            if (!rawScope && writerThread) { return true; }
            // An inherited task must not strand the current token's writer. The
            // thread can relax the shared-context count only after token validation;
            // it can never authorize the old context of a transferred handle.
            if (!StoragePageHandle.OwnsReadScope(this, Volatile.Read(ref _writeEpoch), writerThread)) { return false; }
            int depth = Volatile.Read(ref _writeDepth);
            if (depth > 1 && !writerThread)
            {
                throw new StorageTransactionException(ErrorMessages.MixedThreadMutableScopes);
            }
            return depth > 0;
        }

        private sealed class DebugView
        {
            private readonly global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool.BufferEntry _target;

            public DebugView(global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool.BufferEntry value)
            {
                _target = value;
            }

            public int PinCount => _target.PinCount;
            public bool IsRecycled => _target.IsRecycled;
            public bool WriteInProgress => _target.WriteInProgress;
            public long Version => _target.Version;
            public bool IsDirty => _target.IsDirty;
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Storage.Internal.StorageBufferPool value)
        {
            _ = value;
        }
    }
}
