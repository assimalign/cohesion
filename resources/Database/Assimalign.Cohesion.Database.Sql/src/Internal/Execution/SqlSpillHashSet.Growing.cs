using System;
using System.Numerics;
using System.Runtime.ExceptionServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlSpillHashSet
{
    private (uint Hash, long Position)[]? _fixedPending;
    private int[] _pendingSlots = [];
    private long _pendingBytes;
    private bool _writingExpanded;
    private long _writingBytes;
    private long _sampleLimit;
    private long _sampleBytes;
    private long _readerBytes;
    private long _readerLimit;
    private long _searchReservation;
    private PartitionRun? _buildingLevel;
    private int _highestLevel;
    private (uint Hash, PartitionRun? Level, long Ordinal)[] _recentHits = [];
    private ExceptionDispatchInfo? _growingFailure;
    private const int growingReaderBytes = StorageTempSpace.PageSize + 256;

    private void CreateGrowingDirectory()
    {
        long available = _budget - _metrics.HashMemoryBytes;
        if (available < 8192) { return; }
        _sampleLimit = Math.Min(1048576, Math.Min(_budget / 8, available / 3));
        _readerLimit = Math.Min(8 * growingReaderBytes, available / 5);
        long bytes = 24 + 16 * 24 + _sampleLimit + _readerLimit;
        Reserve(bytes);
        _searchReservation = bytes;
        _recentHits = new (uint, PartitionRun?, long)[16];
        available = _budget - _metrics.HashMemoryBytes;
        // Tuple slots use 16 bytes; an open-addressed table at half load uses
        // another eight per slot. Keep the original block for a pressure handoff.
        int capacity = 1 << BitOperations.Log2((uint)Math.Clamp(available / 64, 1, 262144));
        if (capacity < 4096) { return; }
        _pendingBytes = 48L + 24L * capacity;
        Reserve(_pendingBytes);
        _fixedPending = _pending;
        _pending = new (uint, long)[capacity];
        _pendingSlots = new int[capacity * 2];
    }

    private int PendingSlot(uint key) => (int)((key ^ (key >> 16)) & (uint)(_pendingSlots.Length - 1));

    private void AddPending(uint key, long position)
    {
        if (_pendingSlots.Length != 0)
        {
            int slot = PendingSlot(key);
            while (_pendingSlots[slot] != 0) { slot = (slot + 1) & (_pendingSlots.Length - 1); }
            _pendingSlots[slot] = _pendingCount + 1;
        }
        _pending[_pendingCount++] = (key, position);
        if (_pendingCount == _pending.Length) { FlushBlock(); }
    }

    // The last recursive generation will never offer another row. Its remaining
    // pending keys need no disk copy, even if a later reader revisits the work table.
    internal void FinishGrowing()
    {
        if (_seenFilter.Length == 0) { return; }
        ReleaseGrowingDirectory(keepPending: false);
        ReleaseFilter();
    }

    private void ReleaseGrowingDirectory(bool keepPending)
    {
        _sampleLimit = 0;
        _recentHits = [];
        if (_buildingLevel is not null) { ReleaseLevel(_buildingLevel); }
        foreach (var level in _levels) { if (level is not null) { ReleaseLevel(level); } }
        ReleaseOptional(_searchReservation);
        _searchReservation = 0;
        if (_fixedPending is null) { return; }
        var expanded = _pending;
        int count = _pendingCount;
        _pending = _fixedPending;
        _fixedPending = null;
        _pendingSlots = [];
        _pendingCount = 0;
        if (_writingExpanded)
        {
            // A storage callback may ask for the grant during a flush. That run
            // owns the detached block until its write completes.
            _writingBytes = _pendingBytes;
            _pendingBytes = 0;
            return;
        }
        try
        {
            if (!keepPending) { return; }
            // The payload is already durable in its run. Fold only the directory
            // entries back into the original fixed-size blocks in arrival order.
            for (int start = 0; start < count; start += _pending.Length)
            {
                _pendingCount = Math.Min(count - start, _pending.Length);
                Array.Copy(expanded, start, _pending, 0, _pendingCount);
                if (_pendingCount == _pending.Length) { FlushBlock(); }
            }
        }
        catch (Exception failure) { _growingFailure = ExceptionDispatchInfo.Capture(failure); throw; }
        finally { ReleaseOptional(_pendingBytes); _pendingBytes = 0; }
    }

    private void PrepareSamples(PartitionRun level, long records)
    {
        if (_sampleLimit == 0) { return; }
        long available = _sampleLimit - _sampleBytes;
        long slots = (available - 24) / sizeof(uint);
        if (slots < 16) { return; }
        // Every sixteenth hash identifies a short forward scan. Larger levels
        // use a sparser interval once the bounded directory is full.
        level.Stride = Math.Max(16, 1 + (records - 1) / slots);
        int count = (int)(1 + (records - 1) / level.Stride);
        long bytes = 24L + sizeof(uint) * (long)count;
        level.Samples = new uint[count];
        _sampleBytes += bytes;
        _buildingLevel = level;
    }

    private void ReleaseLevel(PartitionRun level)
    {
        if (level.Samples is { } samples)
        {
            long bytes = 24L + sizeof(uint) * (long)samples.Length;
            level.Samples = null;
            _sampleBytes -= bytes;
        }
        if (level.Reader is not null)
        {
            level.Reader.Dispose();
            level.Reader = null;
            _readerBytes -= growingReaderBytes;
        }
    }

    private void ReleaseOptional(long bytes)
    {
        _metrics.ReleasePlainSelectMemory(bytes);
        _reserved -= bytes;
    }

    private StorageTempRunReader GrowingReader(PartitionRun level)
    {
        if (level.Reader is not null) { return level.Reader; }
        if (_readerBytes + growingReaderBytes <= _readerLimit)
        {
            level.Reader = level.Run.OpenReader(StorageTempSpace.PageSize);
            _readerBytes += growingReaderBytes;
            return level.Reader;
        }
        if (!ReferenceEquals(level, _current))
        {
            CloseIndexReader();
            _indexReader = level.Run.OpenReader(StorageTempSpace.PageSize);
            _current = level;
        }
        return _indexReader!;
    }

    private int RecentSlot(uint key) => (int)((key ^ (key >> 16)) & 15);

    // The hint identifies an index record, never an equality result. Even a
    // repeated hit revalidates the index page and the complete SQL payload.
    private bool MatchesRecent(object?[] row, uint key)
    {
        if (_recentHits.Length == 0) { return false; }
        var hint = _recentHits[RecentSlot(key)];
        if (hint.Hash != key || hint.Level is null) { return false; }
        var reader = GrowingReader(hint.Level);
        reader.SeekFixedRecord(hint.Ordinal);
        if (!Read(reader, out var entry) || entry.Hash != key) { throw Damage(); }
        SqlRowCollector.ObserveSpill?.Invoke("hash-index-probe");
        return Matches(row, key, entry.Position);
    }

    private bool FindGrowingLevel(PartitionRun level, object?[] row, uint key, long low, long end)
    {
        var samples = level.Samples!;
        int left = 0, right = samples.Length;
        while (left < right)
        {
            int mid = left + (right - left) / 2;
            if (samples[mid] < key) { left = mid + 1; }
            else { right = mid; }
        }
        if (left == 0 && samples[0] > key) { return false; }
        low = Math.Max(low, (left - 1) * level.Stride);
        var reader = GrowingReader(level);
        reader.SeekFixedRecord(low);
        while (low++ < end)
        {
            if (!Read(reader, out var entry)) { throw Damage(); }
            SqlRowCollector.ObserveSpill?.Invoke("hash-index-probe");
            if (entry.Hash > key) { break; }
            if (entry.Hash == key && Matches(row, key, entry.Position))
            {
                if (_recentHits.Length != 0) { _recentHits[RecentSlot(key)] = (key, level, low - 1); }
                return true;
            }
        }
        return false;
    }
}
