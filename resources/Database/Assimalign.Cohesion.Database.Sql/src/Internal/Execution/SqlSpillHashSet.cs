using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Values stay in insertion order in the payload run. Index entries contain only the
// SQL hash and a Storage position. The low partition bits select a contiguous region
// in each sorted run. Equal hashes still require the caller's SQL equality comparison.
[DebuggerDisplay("SQL partitioned hash index")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed partial class SqlSpillHashSet : IDisposable, IComparer<(uint Hash, long Position)>
{
    private const int entryBytes = sizeof(uint) + sizeof(long);
    private const int maximumRecord = 16384;
    private readonly StorageTempStatement _statement;
    private readonly SqlStatementMetrics _metrics;
    private readonly IEqualityComparer<object?[]> _comparer;
    private readonly IComparer<object?[]>? _order;
    private readonly CancellationToken _token;
    private readonly long _budget;
    private readonly StorageTempRun _values;
    private ulong[] _seenFilter = [];
    private (uint Hash, long Position)[] _pending;
    private uint[] _samples = [];
    private long _sampleStride;
    // A level contains one run of 2^level full blocks. The storage run counts
    // records with a signed long, so 56 levels cover its entire address space.
    private readonly PartitionRun?[] _levels = new PartitionRun?[56];
    private StorageTempRunReader? _valueReader;
    private long _readerEnd;
    private StorageTempRunReader? _indexReader;
    private PartitionRun? _current;
    private byte[] _buffer = [];
    private long _reserved;
    private long _maxDecoded;
    private bool _collisionReaderCharged;
    private int _pendingCount;
    private uint _usedPartitions;
    private bool _disposed;

    internal int Partitions => BitOperations.PopCount(_usedPartitions);
    internal int Passes { get; private set; }
    internal long GrowingPhysicalBytes { get; private set; }

    internal SqlSpillHashSet(StorageTempStatement statement, SqlStatementMetrics metrics,
        IEqualityComparer<object?[]> comparer, CancellationToken token, long budget, IComparer<object?[]>? order = null)
    {
        _statement = statement;
        _metrics = metrics;
        _comparer = comparer;
        _order = order;
        _token = token;
        _budget = budget;
        // Value writer, value reader and up to two merge readers plus their writer.
        // Includes the fixed block, all run handles and partition directories.
        int blockSize = order is not null ? (int)Math.Clamp((budget - metrics.HashMemoryBytes) / 512, 256, 65536) : 256;
        Reserve((order is not null ? 4L : 5L) * StorageTempSpace.PageSize + 8192 + 16L * blockSize);
        try
        {
            _pending = new (uint, long)[blockSize];
            if (order is null) { CreateSeenFilter(); }
            _values = statement.CreateRun(token);
        }
        catch { ReleaseSeenFilter(); metrics.ReleasePlainSelectMemory(_reserved); throw; }
    }

    internal bool Add(object?[] row)
    {
        uint hash = Key(row);
        if (Contains(row, hash)) { return false; }
        Append(row, hash);
        return true;
    }

    // Migration reads the original UNION HashSet, whose rows are already distinct.
    internal void AppendDistinct(object?[] row)
    {
        _growingFailure?.Throw();
        Append(row, Key(row));
    }

    private void CreateSeenFilter()
    {
        var state = SqlHashSpillMetrics.For(_metrics);
        if (state is null || state.SeenFilterOwner is not null) { return; }
        // At most half of the unclaimed grant. A later reservation can discard
        // this hint in its entirety because the runs retain every accepted key.
        int words = (int)Math.Min(131072, ((_budget - _metrics.HashMemoryBytes) / 2 - 24) / sizeof(ulong));
        if (words < 128) { return; }
        Reserve(24L + sizeof(ulong) * (long)words);
        _seenFilter = new ulong[words];
        CreateGrowingDirectory();
        state.SeenFilterOwner = this;
    }

    internal void ReleaseSeenFilter()
    {
        if (_seenFilter.Length == 0) { return; }
        if (SqlHashSpillMetrics.For(_metrics) is { } state && ReferenceEquals(state.SeenFilterOwner, this))
        { state.SeenFilterOwner = null; }
        try { ReleaseGrowingDirectory(keepPending: true); }
        finally { ReleaseFilter(); }
    }

    private void ReleaseFilter()
    {
        if (_seenFilter.Length == 0) { return; }
        long bytes = 24L + sizeof(ulong) * (long)_seenFilter.Length;
        _seenFilter = [];
        if (SqlHashSpillMetrics.For(_metrics) is { } state && ReferenceEquals(state.SeenFilterOwner, this))
        { state.SeenFilterOwner = null; }
        _metrics.ReleasePlainSelectMemory(bytes);
        _reserved -= bytes;
    }

    // A blocked Bloom filter checks three bits in one word. A missing bit proves
    // absence across all levels and the pending block; hits still compare SQL keys.
    private static ulong SeenMask(uint key)
        => (1UL << (int)key) | (1UL << (int)(key >> 6)) | (1UL << (int)(key >> 12));

    private int SeenWord(uint key) => (int)(((ulong)key * (uint)_seenFilter.Length) >> 32);

    // An immutable membership vector needs no uniqueness check during construction.
    internal void Append(object?[] row, int sqlHash) => Append(row, PartitionKey(sqlHash));

    private uint Key(object?[] row) => PartitionKey(_comparer.GetHashCode(row));

    private static uint PartitionKey(int sqlHash)
    {
        uint hash = SqlHashSpillPartitioning.HashAt(sqlHash, 0);
        // Keep the same partition numbering as the hash join while sorting each
        // partition by all the remaining bits of the comparison hash.
        return BitOperations.RotateRight(hash, SqlHashSpillPartitioning.BitsPerLevel);
    }

    private void Append(object?[] row, uint key)
    {
        if (!SqlTempRowCodec.TryGetLength(row, out int length) || length > maximumRecord)
        { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        long decoded = SqlTempRowCodec.DecodedBytes(row);
        if (decoded > _maxDecoded)
        {
            Reserve((decoded - _maxDecoded) * (_collisionReaderCharged ? 2 : 1));
            _maxDecoded = decoded;
        }
        if (length > _buffer.Length)
        {
            Reserve(length - _buffer.Length);
            _buffer = new byte[length];
        }
        if (!SqlTempRowCodec.TryWrite(row, _buffer, out length)) { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        long position = _values.Position;
        if (_order is null)
        {
            long before = _statement.PhysicalBytes;
            try { _values.Append(_buffer.AsSpan(0, length), _token); }
            finally { GrowingPhysicalBytes += _statement.PhysicalBytes - before; }
        }
        else { _values.Append(_buffer.AsSpan(0, length), _token); }
        if (_seenFilter.Length != 0) { _seenFilter[SeenWord(key)] |= SeenMask(key); }
        if (Passes == 0) { Passes = 1; }
        AddPending(key, position);
        _usedPartitions |= 1U << Partition(key);
    }

    private static int Partition(uint key) => (int)(key >> (32 - SqlHashSpillPartitioning.BitsPerLevel));

    private void FlushBlock()
    {
        if (_recentHits.Length != 0) { Array.Clear(_recentHits); }
        var block = _pending;
        int count = _pendingCount;
        int level = _order is null ? BitOperations.Log2((uint)(block.Length / 256)) : 0;
        if (_order is null) { Array.Sort(_pending, 0, _pendingCount); }
        else
        {
            try { Array.Sort(_pending, 0, _pendingCount, this); }
            // Array.Sort wraps comparer exceptions. A cancelled or damaged temp read
            // has the same SQL boundary as a read during the subsequent merge.
            catch (InvalidOperationException failure) when (failure.InnerException is { } cause)
            { ExceptionDispatchInfo.Throw(cause); }
        }
        long before = _order is null ? _statement.PhysicalBytes : 0;
        _pendingCount = 0;
        Array.Clear(_pendingSlots);
        // A growing block compares only hash/position pairs and writes synchronously with
        // its reserved workspace. Neither sorting nor Storage requests statement memory here.
        PartitionRun? next = null;
        try
        {
            next = new(_statement.CreateRun(_token));
            PrepareSamples(next, count);
            for (int i = 0; i < count; i++) { Write(next, block[i]); }
            next.Seal(_token);
            while (_levels[level] is { } prior)
            {
                PartitionRun merged = Merge(prior, next);
                CloseIndexReader();
                _levels[level++] = null;
                Close(prior.Run);
                Close(next.Run);
                next = merged;
                Passes = Math.Max(Passes, _order is null ? merged.Passes : level + 1);
            }
            _levels[level] = next;
            _highestLevel = Math.Max(_highestLevel, level);
            next = null;
        }
        // Record the first failure so later probes cannot read a half-written growing level.
        catch (Exception failure)
        {
            if (_order is null) { _growingFailure ??= ExceptionDispatchInfo.Capture(failure); }
            throw;
        }
        finally
        {
            if (next is not null) { ReleaseLevel(next); Close(next.Run); }
            if (_order is null) { GrowingPhysicalBytes += _statement.PhysicalBytes - before; }
        }
    }

    private PartitionRun Merge(PartitionRun first, PartitionRun second)
    {
        CloseIndexReader();
        var merged = new PartitionRun(_statement.CreateRun(_token));
        try
        {
            if (_sampleLimit != 0) { ReleaseLevel(first); ReleaseLevel(second); }
            PrepareSamples(merged, first.Run.RecordCount + second.Run.RecordCount);
            using var left = first.Run.OpenReader(StorageTempSpace.PageSize);
            using var right = second.Run.OpenReader(StorageTempSpace.PageSize);
            bool hasLeft = Read(left, out var a);
            bool hasRight = Read(right, out var b);
            SqlRowCollector.ObserveSpill?.Invoke("hash-index-merge");
            while (hasLeft || hasRight)
            {
                if (!hasRight || hasLeft && Compare(a, b) <= 0)
                { Write(merged, a); hasLeft = Read(left, out a); }
                else { Write(merged, b); hasRight = Read(right, out b); }
            }
            merged.Seal(_token);
            merged.Passes = Math.Max(first.Passes, second.Passes) + 1;
            return merged;
        }
        catch { ReleaseLevel(merged); Close(merged.Run); throw; }
    }

    internal void Seal()
    {
        _growingFailure?.Throw();
        if (_pendingCount > 0) { FlushBlock(); }
        _values.Seal(_token);
        // An immutable vector is probed repeatedly. Merge residual levels once so
        // every probe searches just one partition of one index.
        int first = -1;
        for (int i = 0; i < _levels.Length; i++)
        {
            if (_levels[i] is not { } next) { continue; }
            if (first < 0) { first = i; continue; }
            var prior = _levels[first]!;
            var merged = Merge(prior, next);
            _levels[first] = merged;
            _levels[i] = null;
            Close(prior.Run);
            Close(next.Run);
            Passes = _order is null ? Math.Max(Passes, merged.Passes) : Passes + 1;
        }
        // Only the index and payload readers, one decoded value and their handles
        // survive the build. Return the merge workspace before the outer plan runs.
        ReleaseSeenFilter();
        long freed = _reserved - (2L * StorageTempSpace.PageSize + 2048 + _buffer.Length + _maxDecoded);
        _pending = [];
        _metrics.ReleasePlainSelectMemory(freed);
        _reserved -= freed;
        if (first >= 0) { Sample(_levels[first]!.Run); }
    }

    int IComparer<(uint Hash, long Position)>.Compare((uint Hash, long Position) first, (uint Hash, long Position) second)
        => Compare(first, second);

    // Order equal hashes by SQL value. Even an adversarial hash collision probes
    // in logarithmic time, and duplicate rows can never hide a later colliding key.
    private int Compare((uint Hash, long Position) first, (uint Hash, long Position) second)
    {
        int byHash = first.Hash.CompareTo(second.Hash);
        if (byHash != 0 || _order is null || first.Position == second.Position) { return byHash; }
        if (!_collisionReaderCharged)
        {
            Reserve(StorageTempSpace.PageSize + _maxDecoded);
            _collisionReaderCharged = true;
        }
        return _order.Compare(ReadValue(first.Position), ReadValue(second.Position));
    }

    // A bounded sparse directory avoids a disk read for every comparison of a
    // binary search. Always start one sample before the first matching hash so
    // a collision range crossing a sampled boundary is searched in full.
    private void Sample(StorageTempRun run)
    {
        long capacity = Math.Min(65536, (_budget - _metrics.HashMemoryBytes) / 64);
        if (capacity < 16) { return; }
        _sampleStride = Math.Max(16, (run.RecordCount + capacity - 1) / capacity);
        int count = (int)((run.RecordCount + _sampleStride - 1) / _sampleStride);
        Reserve(32L + count * sizeof(uint));
        _samples = new uint[count];
        using var reader = run.OpenReader(StorageTempSpace.PageSize);
        for (int i = 0; i < count; i++)
        {
            reader.SeekFixedRecord(i * _sampleStride);
            if (!Read(reader, out var entry)) { throw Damage(); }
            _samples[i] = entry.Hash;
        }
    }

    internal bool Contains(object?[] row) => Contains(row, Key(row));

    private bool Contains(object?[] row, uint key)
    {
        _token.ThrowIfCancellationRequested();
        _growingFailure?.Throw();
        if (_seenFilter.Length != 0)
        {
            ulong mask = SeenMask(key);
            if ((_seenFilter[SeenWord(key)] & mask) != mask) { return false; }
        }
        int partition = Partition(key);
        if ((_usedPartitions & (1U << partition)) == 0) { return false; }
        if (_order is null && MatchesRecent(row, key)) { return true; }
        if (_pendingSlots.Length != 0)
        {
            int slot = PendingSlot(key);
            while (_pendingSlots[slot] != 0)
            {
                int index = _pendingSlots[slot] - 1;
                if (_pending[index].Hash == key && Matches(row, key, _pending[index].Position)) { return true; }
                slot = (slot + 1) & (_pendingSlots.Length - 1);
            }
        }
        else
        {
            for (int i = 0; i < _pendingCount; i++)
            {
                if (_pending[i].Hash == key && Matches(row, key, _pending[i].Position)) { return true; }
            }
        }
        // A growing level holds more rows than all smaller levels together.
        // Probe the most probable level first after the pending and recent hits.
        int levelCount = _order is null ? _highestLevel + 1 : _levels.Length;
        for (int offset = 0; offset < levelCount; offset++)
        {
            var level = _levels[_order is null ? _highestLevel - offset : offset];
            if (level is null) { continue; }
            long low = level.Starts[partition], end = level.Starts[partition + 1];
            if (low == end) { continue; }
            if (level.Samples is not null)
            {
                if (FindGrowingLevel(level, row, key, low, end)) { return true; }
                continue;
            }
            if (!ReferenceEquals(level, _current))
            {
                CloseIndexReader();
                _indexReader = level.Run.OpenReader(StorageTempSpace.PageSize);
                _current = level;
            }
            long high = end;
            if (_samples.Length != 0)
            {
                int left = 0, right = _samples.Length;
                while (left < right)
                {
                    int mid = left + (right - left) / 2;
                    if (_samples[mid] < key) { left = mid + 1; }
                    else { right = mid; }
                }
                low = Math.Max(low, (left - 1) * _sampleStride);
                high = _sampleStride <= 32 ? low : Math.Min(end, left * _sampleStride + 1);
            }
            while (low < high)
            {
                long mid = low + (high - low) / 2;
                _indexReader!.SeekFixedRecord(mid);
                if (!Read(_indexReader, out var candidate)) { throw Damage(); }
                if (candidate.Hash < key) { low = mid + 1; }
                else { high = mid; }
            }
            if (low == end) { continue; }
            _indexReader!.SeekFixedRecord(low);
            while (low++ < end)
            {
                if (!Read(_indexReader, out var candidate)) { throw Damage(); }
                SqlRowCollector.ObserveSpill?.Invoke("hash-index-probe");
                if (candidate.Hash > key) { break; }
                if (candidate.Hash != key) { continue; }
                if (Matches(row, key, candidate.Position)) { return true; }
                if (_order is not null) { return FindCollision(row, key, low, end); }
            }
        }
        return false;
    }

    private bool Matches(object?[] row, uint key, long position)
    {
        var candidate = ReadValue(position);
        if (candidate.Length != row.Length || Key(candidate) != key) { throw Damage(); }
        return _comparer.Equals(row, candidate);
    }

    private bool FindCollision(object?[] row, uint key, long low, long high)
    {
        while (low < high)
        {
            long mid = low + (high - low) / 2;
            _indexReader!.SeekFixedRecord(mid);
            if (!Read(_indexReader, out var entry)) { throw Damage(); }
            int order = entry.Hash.CompareTo(key);
            if (order == 0) { order = _order!.Compare(ReadValue(entry.Position), row); }
            if (order == 0) { return true; }
            if (order < 0) { low = mid + 1; }
            else { high = mid; }
        }
        return false;
    }

    private object?[] ReadValue(long position)
    {
        if (position < 0 || position >= _values.Position) { throw Damage(); }
        if (_valueReader is null || position >= _readerEnd)
        {
            _valueReader?.Dispose();
            _valueReader = _values.IsSealed ? _values.OpenReader(StorageTempSpace.PageSize)
                : _values.OpenPrefixReader(StorageTempSpace.PageSize);
            _readerEnd = _values.Position;
        }
        _valueReader.Seek(position);
        if (!_valueReader.TryRead(_buffer, out int size, _token) ||
            !SqlTempRowCodec.TryDecode(_buffer.AsSpan(0, size), out var candidate)) { throw Damage(); }
        return candidate;
    }

    private void Write(PartitionRun target, (uint Hash, long Position) entry)
    {
        if (target.Samples is { } samples && target.Run.RecordCount % target.Stride == 0)
        { samples[target.Run.RecordCount / target.Stride] = entry.Hash; }
        Span<byte> record = stackalloc byte[entryBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(record, entry.Hash);
        BinaryPrimitives.WriteInt64LittleEndian(record[sizeof(uint)..], entry.Position);
        target.Run.Append(record, _token);
        target.Starts[Partition(entry.Hash) + 1]++;
    }

    private bool Read(StorageTempRunReader reader, out (uint Hash, long Position) entry)
    {
        Span<byte> record = stackalloc byte[entryBytes];
        if (!reader.TryRead(record, out int size, _token)) { entry = default; return false; }
        if (size != entryBytes) { throw Damage(); }
        entry = (BinaryPrimitives.ReadUInt32LittleEndian(record), BinaryPrimitives.ReadInt64LittleEndian(record[sizeof(uint)..]));
        return true;
    }

    private static SqlExecutionException Damage() => new(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);

    private void Reserve(long bytes)
    {
        if (bytes > _budget - _metrics.HashMemoryBytes && _order is SqlMembershipHashIndex membership)
        { membership.ReleaseCache(); }
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        _reserved += bytes;
    }

    private void CloseIndexReader()
    {
        _indexReader?.Dispose();
        _indexReader = null;
        _current = null;
    }

    private static void Close(StorageTempRun? run)
    {
        try { run?.Dispose(); }
        catch (StorageTempException) { } // Storage records the failed close.
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        FinishGrowing();
        CloseIndexReader();
        _valueReader?.Dispose();
        Close(_values);
        foreach (var level in _levels) { Close(level?.Run); }
        _metrics.ReleasePlainSelectMemory(_reserved);
    }

    [DebuggerDisplay("SQL hash partition directory")]
    [DebuggerTypeProxy(typeof(PartitionRun.DebugView))]
    private sealed class PartitionRun
    {
        internal PartitionRun(StorageTempRun run) { Run = run; }
        internal StorageTempRun Run { get; }
        internal long[] Starts { get; } = new long[SqlHashSpillPartitioning.Count + 1];
        internal uint[]? Samples { get; set; }
        internal long Stride { get; set; }
        internal StorageTempRunReader? Reader { get; set; }
        internal int Passes { get; set; } = 1;

        internal void Seal(CancellationToken token)
        {
            Run.Seal(token);
            for (int i = 1; i < Starts.Length; i++) { Starts[i] += Starts[i - 1]; }
        }

        private sealed class DebugView
        {
            public DebugView(PartitionRun target) { }
        }
    }

    private sealed class DebugView
    {
        public DebugView(SqlSpillHashSet target) { }
    }
}
