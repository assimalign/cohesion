using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The build is indexed once. A probe visits only its hash's chunks, backwards, and
// leaves residual evaluation and candidate accounting at the original caller boundary.
[System.Diagnostics.DebuggerDisplay("SQL indexed hash join spill")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlHashJoinSpill.DebugView))]
internal sealed class SqlHashJoinSpill : IDisposable
{
    internal const int ChunkBytes = 8192;
    internal const long OperatorBytes = 2048;
    internal const int DirectoryEntryBytes = 48;
    internal const long ReaderBytes = 8704;
    private const int headerBytes = 13;
    private const ulong hashSeed = 14695981039346656037UL;
    private const int maximumOpenBuildRuns = 32;
    internal static long DirectoryBytes(int capacity) => 24 + (long)DirectoryEntryBytes * capacity;
    internal static long BitmapBytes(long count) => 24 + (((count + 7) / 8 + 7) & ~7L);
    internal static long CachedRecordBytes(object?[] row) => 32 + SqlTempRowCodec.DecodedBytes(row);
    private static bool FitsCache(object?[] row, long budget) => CachedRecordBytes(row) + 152 <= budget / 4;
    internal static long BuildSorterGrant(int bound) => Math.Max(65536, 32768 + 2L * (8192 + bound));
    internal static long MinimumBuildBytes(int bound, long decoded, int keys)
        => OperatorBytes + keys + BuildSorterGrant(bound) + 32768 + 2L * bound + 2 * decoded;

    internal static long SorterCharge(long grant) => grant;
    private readonly SqlHashJoinPath _keys;
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly bool _trackUnmatched;
    private readonly StorageTempStatement _statement;
    private readonly SqlHashSpillMetrics _counters;
    private readonly byte[] _families;
    private readonly Action<string, long>? _observe;
    private int _bound;
    private long _sorterGrant;
    private StorageTempSorter? _sorter;
    private StorageTempRun? _prefix;
    private StorageTempRun? _index;
    private Chunk[] _directory = [];
    private int _chunks;
    private byte[] _matched = [];
    private StorageTempRunReader? _reader;
    private byte[] _buffer = [];
    private CachedChunk? _newest;
    private CachedChunk? _oldest;
    private int _currentEntry = -1;
    private BuildRecord _current;
    private long _cacheBytes;
    private long _cacheGrant;
    private long _reserved;
    private long _scratch;
    private long _maximumDecoded;
    private long _maximumChunk;
    private int _count;
    private int _width = -1;
    private bool _sealed;
    private bool _disposed;
    private bool _charged;
    private bool _fullDebt;
    private ulong _directoryHash = hashSeed;
    private CancellationToken _buildToken;
    internal SqlHashJoinSpill? NextOptionalArena;
    internal long OptionalArenaBytes => _sorterGrant - BuildSorterGrant(_bound);

    internal SqlExpressionEvaluator? Evaluator { get; }

    internal SqlHashJoinSpill(SqlDatabaseSession owner, SqlHashJoinPath keys,
        SqlStatementMetrics metrics, long budget, bool trackUnmatched, SqlExpressionEvaluator? evaluator = null)
    {
        if (budget < 262144)
        { throw SqlExecutionException.StatementMemoryBudget(budget); }
        Evaluator = evaluator;
        _keys = keys; _metrics = metrics; _budget = budget; _trackUnmatched = trackUnmatched;
        _bound = Math.Min(SqlTempRowCodec.InitialBufferBytes, SqlTempSort.Bound(budget));
        _sorterGrant = BuildSorterGrant(_bound);
        _families = new byte[keys.InnerOrdinals.Length];
        _observe = SqlPlanExecutor.ObserveHashSpill;
        _statement = SqlHashSpillMetrics.JoinTemp(metrics, owner);
        _counters = SqlHashSpillMetrics.For(metrics)!;
        // Drain the retiring table to a single writer before allocating an arena.
        // Only this writer and bounded codec transients use the handoff allowance.
        _prefix = _statement.CreateRun();
        _observe?.Invoke("join-handoff", 0);
        if (trackUnmatched) { _counters.BeginFullJoin(); _fullDebt = true; }
    }

    internal void AdoptBuild(SqlHashJoinTable owner, CancellationToken token, long probeBytes = 0)
    {
        owner.ExportSpillPrefix(this, token, probing: probeBytes != 0);
        StartSorter(token, probeBytes);
    }

    // When a chain has several small builds the biggest one alone may
    // not fund its own sorter. Close its writer before opening another.
    internal void ClosePrefix(CancellationToken token) => _prefix!.Seal(token);

    internal bool CanStartSorter()
    {
        long required = MinimumBuildBytes(_bound, _maximumDecoded, _families.Length);
        return required <= _metrics.RemainingHashMemory(_budget, required);
    }

    internal void StartSorter(CancellationToken token, long probeBytes = 0, bool closed = false)
    {
        if (probeBytes != 0) { Reserve(probeBytes); }
        _scratch = 32768 + 2L * _bound + 2 * _maximumDecoded;
        long minimum = MinimumBuildBytes(_bound, _maximumDecoded, _families.Length);
        long available = _metrics.RemainingHashMemory(_budget, minimum);
        if (available < minimum) { Refuse(); }
        _sorterGrant = Math.Max(BuildSorterGrant(_bound), Math.Min(int.MaxValue,
            Math.Min(available / 2, available - OperatorBytes - _families.Length - _scratch)));
        Reserve(OperatorBytes + _families.Length + SorterCharge(_sorterGrant) + _scratch);
        _charged = true;
        if (!closed) { ClosePrefix(token); }
        _sorter = StorageTempSorter.Create(_statement, _sorterGrant, _bound, maximumOpenBuildRuns);
        foreach (var record in ReadPrefix(_prefix!, token)) { _sorter.Append(record.Key.Span, record.Value.Span, token); }
        _prefix!.Dispose(); _prefix = null;
        _buildToken = token;
        if (_sorterGrant > BuildSorterGrant(_bound))
        {
            System.Diagnostics.Debug.Assert(!_counters.HasOptionalArenas);
            _counters.AddOptionalArena(this);
        }
        if (probeBytes != 0)
        {
            // Size the sorter and cache with the active key still charged.
            // The probe iterator takes over the reservation at its first move.
            Seal(token);
            Release(probeBytes);
        }
    }

    internal void ImportMatches(bool[] matched)
    {
        Reserve(BitmapBytes(_count));
        _matched = new byte[(_count + 7L) / 8];
        for (int i = 0; i < _count; i++)
        { if (matched[i]) { _matched[i / 8] |= (byte)(1 << (i % 8)); } }
    }

    internal void Add(object?[] row, CancellationToken token)
    {
        bool valid = _keys.TryHash(row, _keys.InnerOrdinals, out int hash);
        if (valid || _trackUnmatched) { AddHashed(row, valid, hash, token); }
    }

    internal void AddHashed(object?[] row, bool valid, int hash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ValidateKeys(row, _keys.InnerOrdinals);
        if (_width < 0) { _width = row.Length; }
        if (row.Length != _width || _count == int.MaxValue) { Refuse(); }
        // Charge the original width, including framing. The packed index may
        // be much smaller but FULL must still be able to sort unpacked rows.
        if (!SqlTempRowCodec.TryGetSpillLength(row, _metrics, _budget, out int originalLength)) { Refuse(); }
        if (!FitsCache(row, _budget)) { throw SqlExecutionException.SpillRowBudget(originalLength, _budget); }
        if (originalLength + 48L > _bound)
        {
            _bound = SqlTempSort.Admit(_budget, _bound, originalLength + 48L, _budget);
            // The suffix can exceed every width in the retiring table. Reuse
            // the arena yield to drain it before changing the merge stride.
            if (_charged) { ResizeBuildSorter(token); }
        }
        long decoded = SqlTempRowCodec.DecodedBytes(row) + 24 + 8L * row.Length;
        _maximumDecoded = Math.Max(_maximumDecoded, decoded);
        if (_charged)
        {
            long scratch = 32768 + 2L * _bound + 2 * _maximumDecoded;
            if (scratch > _scratch)
            {
                Reserve(scratch - _scratch); _scratch = scratch;
            }
        }
        int start = 0, end = row.Length;
        while (start < end && row[start] is null) { start++; }
        while (end > start && row[end - 1] is null) { end--; }
        var value = Pack(Encode(row.AsSpan(start, end - start)));
        // The unique (hash, ordinal) prefix determines the entire ordering.
        // Passing one key lets the sorter use the index frame on disk as well.
        var bytes = new byte[headerBytes + value.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, unchecked((uint)hash));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), (uint)_count++);
        bytes[8] = valid ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(9), start);
        value.CopyTo(bytes, headerBytes);
        if (_charged) { _sorter!.Append(bytes, default, token); }
        else { _prefix!.Append(bytes, token); }
        _observe?.Invoke("join-input", _count);
    }

    private static IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value)> ReadPrefix(StorageTempRun run, CancellationToken token)
    {
        using var reader = run.OpenReader(StorageTempSpace.PageSize);
        var bytes = new byte[run.MaximumRecordLength];
        while (reader.TryRead(bytes, out int size, token))
        {
            if (size <= headerBytes) { Damage(); }
            yield return (bytes.AsMemory(0, size), default);
        }
    }

    private void ResizeBuildSorter(CancellationToken token)
    {
        _counters.RemoveOptionalArena(this);
        _observe?.Invoke("join-sorter-yield", _sorterGrant);
        // Consolidate under the old grant, then drain that run before allocating the new minimum arena.
        using var run = _statement.CreateRun(token);
        using (var sorted = _sorter!.Complete(token))
        {
            SqlHashSpillMetrics.Sort(_metrics, _statement, _sorter);
            while (sorted.MoveNext(token)) { run.Append(sorted.Key.Span, token); }
        }
        _sorter.Dispose(); _sorter = null; run.Seal(token);
        Release(SorterCharge(_sorterGrant)); _sorterGrant = BuildSorterGrant(_bound);
        Reserve(SorterCharge(_sorterGrant));
        _sorter = StorageTempSorter.CreateWithSortedPrefix(_statement, _sorterGrant, _bound,
            ReadPrefix(run, token), maximumOpenBuildRuns, token);
        _observe?.Invoke("join-sorter-minimum", _sorterGrant);
    }

    internal void YieldOptionalArena() => ResizeBuildSorter(_buildToken);

    internal void Seal(CancellationToken token)
    {
        if (_sealed) { return; }
        try { BuildIndex(token); }
        catch { Dispose(); throw; }
    }

    private void BuildIndex(CancellationToken token)
    {
        _observe?.Invoke("join-seal", _sorterGrant);
        _counters.RemoveOptionalArena(this);
        long decodedTarget = Math.Min(_budget / 4, BuildSorterGrant(_bound) + 32768 + _bound - ReaderBytes);
        _index = _statement.CreateRun(token);
        using var directory = _statement.CreateRun(token);
        using (var sorted = _sorter!.Complete(token))
        {
            SqlHashSpillMetrics.Sort(_metrics, _statement, _sorter);
            int size = 0, count = 0, first = 0;
            uint firstHash = 0, lastHash = 0;
            long position = 0, decoded = 24, lastOrdinal = -1;
            ulong checksum = hashSeed;
            while (sorted.MoveNext(token))
            {
                var encoded = sorted.Key.Span;
                // Verify every record once while the merge already has to decode
                // it to preserve the original chunk boundaries and admission.
                var record = Decode(encoded);
                uint hash = unchecked((uint)record.Hash);
                if (first + count != 0 && (hash < lastHash || hash == lastHash && record.Ordinal <= lastOrdinal)) { Damage(); }
                long bytes = CachedRecordBytes(record.Row);
                if (count != 0 && (size + encoded.Length + 4L > ChunkBytes || decoded + bytes + 128 > decodedTarget))
                {
                    WriteChunk(directory, firstHash, lastHash, position, first, count, size, decoded, checksum, token);
                    first += count; count = 0; size = 0; decoded = 24; checksum = hashSeed;
                }
                if (count == 0) { position = _index.Position; firstHash = hash; }
                lastHash = hash; lastOrdinal = record.Ordinal; count++; size += encoded.Length + 4; decoded += bytes;
                checksum = HashRecord(checksum, encoded);
                _index.Append(encoded, token);
            }
            if (count != 0) { WriteChunk(directory, firstHash, lastHash, position, first, count, size, decoded, checksum, token); }
        }
        _sorter.Dispose(); _sorter = null;
        _index.Seal(token); directory.Seal(token);
        Release(SorterCharge(_sorterGrant) + _scratch); _scratch = 0;
        if (_trackUnmatched && _matched.Length == 0)
        {
            long bytes = BitmapBytes(_count);
            Reserve(bytes); _matched = new byte[(_count + 7L) / 8];
        }
        _scratch = ReaderBytes + _bound + 2 * _maximumDecoded;
        Reserve(_scratch);
        _observe?.Invoke("join-seal-scratch", _scratch);
        // Directory growth happens after the arena and final merge readers retire.
        // Its minimum therefore never depends on the optional build-sorter extra.
        using (var reader = directory.OpenReader(StorageTempSpace.PageSize))
        {
            Span<byte> bytes = stackalloc byte[48];
            int first = 0;
            long position = 0;
            ulong directoryHash = hashSeed;
            while (reader.TryRead(bytes, out int size, token))
            {
                if (size != 48) { Damage(); }
                directoryHash = HashBytes(directoryHash, bytes);
                var chunk = new Chunk(BinaryPrimitives.ReadUInt32LittleEndian(bytes), BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]),
                    BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]), BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[22..]),
                    BinaryPrimitives.ReadInt64LittleEndian(bytes[24..]), BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]));
                if (chunk.First != first || chunk.Count == 0 || chunk.Count > _count - first ||
                    chunk.Decoded < 24 || chunk.Decoded > _budget / 4 - 128 || chunk.FirstHash > chunk.LastHash ||
                    chunk.Position != position || chunk.Position >= _index.Position) { Damage(); }
                position = BinaryPrimitives.ReadInt64LittleEndian(bytes[40..]);
                AddChunk(chunk); first += chunk.Count;
            }
            if (first != _count || position != _index.Position || directoryHash != _directoryHash) { Damage(); }
        }
        _cacheGrant = Math.Min(_budget / 4, _metrics.RemainingHashMemory(_budget, _maximumChunk + 128));
        if (_cacheGrant < _maximumChunk + 128) { Refuse(); }
        Reserve(_cacheGrant);
        _sealed = true;
        SqlHashSpillMetrics.RefreshJoin(_metrics, _statement);
        _observe?.Invoke("join-index-chunks", _chunks);
        _observe?.Invoke("join-partitioned", _count);
    }

    private void WriteChunk(StorageTempRun run, uint firstHash, uint lastHash, long position, int first,
        int count, int size, long decoded, ulong checksum, CancellationToken token)
    {
        Span<byte> bytes = stackalloc byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, firstHash); BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], lastHash);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], position); BinaryPrimitives.WriteInt32LittleEndian(bytes[16..], first);
        // Multi-record chunks fit in 8 KiB. A singleton takes its size from the first read.
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[20..], checked((ushort)count));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[22..], count == 1 ? (ushort)0 : checked((ushort)size));
        BinaryPrimitives.WriteInt64LittleEndian(bytes[24..], decoded);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[32..], checksum);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[40..], _index!.Position);
        _directoryHash = HashBytes(_directoryHash, bytes);
        run.Append(bytes, token);
    }

    private static ulong HashRecord(ulong hash, ReadOnlySpan<byte> bytes)
        => HashBytes(unchecked((hash ^ (uint)bytes.Length) * 1099511628211UL), bytes);

    private static ulong HashBytes(ulong hash, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes) { hash = unchecked((hash ^ value) * 1099511628211UL); }
        return hash;
    }

    private void AddChunk(Chunk chunk)
    {
        if (_chunks == _directory.Length)
        {
            int capacity = _chunks == 0 ? 16 : checked(_chunks * 2);
            long allocation = DirectoryBytes(capacity);
            Reserve(allocation);
            var directory = new Chunk[capacity]; _directory.CopyTo(directory, 0);
            if (_directory.Length != 0) { Release(DirectoryBytes(_directory.Length)); }
            _directory = directory;
        }
        _directory[_chunks++] = chunk; _maximumChunk = Math.Max(_maximumChunk, chunk.Decoded);
    }

    internal IEnumerable<int> Probe(object?[] outer, CancellationToken token, int after = -1)
    {
        Seal(token);
        if (after < 0 && _keys.OuterExpressions is not null)
        { SqlHashJoinTable.ReserveProbe(_keys, outer, _metrics, _budget); }
        try
        {
            ValidateKeys(outer, _keys.OuterOrdinals);
            if (!_keys.TryHash(outer, _keys.OuterOrdinals, out int composed)) { yield break; }
            uint hash = unchecked((uint)composed);
            int low = 0, high = _chunks;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (_directory[middle].LastHash < hash) { low = middle + 1; } else { high = middle; }
            }
            // The records stand by hash and then by ordinal. Reading forward gives the rows of
            // one key in the order in which they were added, as the table in memory does.
            for (int chunk = low; chunk < _chunks && _directory[chunk].FirstHash <= hash; chunk++)
            {
                Load(chunk, token);
                for (int i = 0; i < _directory[chunk].Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var cached = _directory[chunk].Cached ?? Load(chunk, token);
                    if (!cached.Matches(i, hash)) { continue; }
                    _current = ReadCandidate(cached, i, token);
                    if (_current.Ordinal > after && (!_keys.Computed || _keys.EqualKeys(outer, _current.Row)))
                    {
                        _currentEntry = _directory[chunk].First + i;
                        yield return _currentEntry;
                    }
                    ClearCandidate();
                }
            }
        }
        finally
        {
            ClearCandidate();
            if (after < 0 && _keys.OuterExpressions is not null) { SqlHashJoinTable.ReleaseProbe(_keys, outer, _metrics); }
        }
    }

    private void ClearCandidate()
    {
        _currentEntry = -1;
        _current = default;
    }

    private ReadOnlySpan<byte> ReadRecord(CancellationToken token)
    {
        if (!_reader!.TryRead(_buffer, out int size, token) || size <= headerBytes) { Damage(); }
        _counters.ProbeBytesRead += size + 4L;
        return _buffer.AsSpan(0, size);
    }

    private CachedChunk Load(int at, CancellationToken token)
    {
        ref var chunk = ref _directory[at];
        if (chunk.Cached is { } hit)
        {
            if (hit != _newest) { Unlink(hit); Prepend(hit); }
            return hit;
        }
        if (_reader is null)
        {
            _reader = _index!.OpenReader(StorageTempSpace.PageSize);
            _buffer = new byte[_bound];
            _observe?.Invoke("join-reader", 1);
        }
        _reader.Seek(chunk.Position);
        var record = ReadRecord(token);
        int size = chunk.Count == 1 ? record.Length + 4 : chunk.Size;
        // UTF-8 can be larger than the charged UTF-16 row. In that case keep
        // just headers and per-record checksums and seek again on a match.
        bool headersOnly = size > chunk.Decoded;
        int capacity = headersOnly ? chunk.Count * (4 + headerBytes + sizeof(ulong)) : size;
        if (capacity > chunk.Decoded) { Damage(); }
        var cached = TakeBuffer(at, capacity, headersOnly);
        ulong checksum = hashSeed;
        uint previous = 0;
        long ordinal = -1;
        int end = 4 * (chunk.Count + 1);
        for (int i = 0; i < chunk.Count; i++)
        {
            if (i != 0) { record = ReadRecord(token); }
            uint hash = BinaryPrimitives.ReadUInt32BigEndian(record);
            long next = BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            int start = BinaryPrimitives.ReadInt32BigEndian(record[9..]);
            if (next >= _count || record[8] > 1 || start < 0 || start > _width ||
                (i == 0 ? hash != chunk.FirstHash : hash < previous || hash == previous && next <= ordinal)) { Damage(); }
            checksum = HashRecord(checksum, record);
            previous = hash; ordinal = next;
            end = cached.Store(i, end, record);
        }
        if (previous != chunk.LastHash || end != capacity + 4 || checksum != chunk.Checksum) { Damage(); }
        chunk.Cached = cached;
        Prepend(cached);
        _cacheBytes += chunk.Decoded + 128;
        _counters.ReadJoinChunk();
        _observe?.Invoke("join-batch-live", chunk.Count);
        return cached;
    }

    private CachedChunk TakeBuffer(int at, int capacity, bool headersOnly)
    {
        // Keep the same eviction thresholds as the decoded cache. Recycle an
        // evicted node and its array only within the incoming chunk's charge.
        CachedChunk? reuse = null;
        while (_cacheBytes + _maximumChunk + 128 > _cacheGrant)
        {
            var tail = _oldest!;
            Unlink(tail);
            ref var evicted = ref _directory[tail.Index];
            evicted.Cached = null;
            _cacheBytes -= evicted.Decoded + 128;
            reuse = tail;
        }
        var result = reuse ?? new CachedChunk();
        result.Reset(at, capacity, _directory[at].Decoded, headersOnly);
        return result;
    }

    private void Prepend(CachedChunk node)
    {
        node.Next = _newest;
        if (_newest is null) { _oldest = node; }
        else { _newest.Previous = node; }
        _newest = node;
    }

    private void Unlink(CachedChunk node)
    {
        if (node.Previous is null) { _newest = node.Next; }
        else { node.Previous.Next = node.Next; }
        if (node.Next is null) { _oldest = node.Previous; }
        else { node.Next.Previous = node.Previous; }
        node.Next = node.Previous = null;
    }

    private BuildRecord ReadCandidate(CachedChunk chunk, int index, CancellationToken token)
    {
        var record = chunk.Record(index);
        if (chunk.HeadersOnly)
        {
            _reader!.Seek(_directory[chunk.Index].Position);
            for (int i = 0; i < index; i++) { ReadRecord(token); }
            var bytes = ReadRecord(token);
            if (HashRecord(hashSeed, bytes) != BinaryPrimitives.ReadUInt64LittleEndian(record[headerBytes..])) { Damage(); }
            record = bytes;
        }
        return Decode(record);
    }

    private BuildRecord Entry(int entry)
    {
        if (entry >= 0 && _currentEntry == entry) { return _current; }
        int low = 0, high = _chunks;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_directory[middle].First <= entry) { low = middle + 1; } else { high = middle; }
        }
        int chunk = low - 1;
        if (chunk < 0 || entry >= _directory[chunk].First + _directory[chunk].Count) { Damage(); }
        return ReadCandidate(Load(chunk, CancellationToken.None), entry - _directory[chunk].First, CancellationToken.None);
    }
    internal object?[] RowAt(int entry) => Entry(entry).Row;
    internal IEnumerable<object?[]> ProbeRows(object?[] outer, CancellationToken token)
    { foreach (int entry in Probe(outer, token)) { yield return RowAt(entry); } }
    internal void MarkMatched(int entry)
    { long ordinal = Entry(entry).Ordinal; _matched[ordinal / 8] |= (byte)(1 << (int)(ordinal % 8)); }

    internal IEnumerable<object?[]> Unmatched(CancellationToken token)
    {
        Seal(token);
        CloseCache(); _cacheBytes = 0; Release(_cacheGrant + _scratch); _cacheGrant = 0; _scratch = 0;
        if (_directory.Length != 0) { Release(DirectoryBytes(_directory.Length)); _directory = []; _chunks = 0; }
        // An ordinal sort avoids retaining a second copy of the entire build on disk.
        long readerBytes = ReaderBytes + _bound + 2 * _maximumDecoded;
        long grant = Math.Min(int.MaxValue, _metrics.RemainingHashMemory(_budget, readerBytes + BuildSorterGrant(_bound)) - readerBytes);
        if (grant < BuildSorterGrant(_bound)) { Refuse(); }
        Reserve(readerBytes + grant);
        try
        {
            using var sorter = StorageTempSorter.Create(_statement, grant, _bound, 64);
            _observe?.Invoke("join-match-sort-live", grant);
            using (var reader = _index!.OpenReader(StorageTempSpace.PageSize))
            {
                var buffer = new byte[_index.MaximumRecordLength];
                while (reader.TryRead(buffer, out int size, token))
                {
                    var record = Decode(buffer.AsSpan(0, size));
                    if ((_matched[record.Ordinal / 8] & 1 << (int)(record.Ordinal % 8)) != 0) { continue; }
                    var key = SqlHashSpillPartitioning.OrdinalKey(record.Ordinal, 0);
                    sorter.Append(key, Encode(record.Row), token);
                }
            }
            _index.Dispose(); _index = null;
            _matched = []; Release(BitmapBytes(_count));
            using var sorted = sorter.Complete(token);
            SqlHashSpillMetrics.Sort(_metrics, _statement, sorter);
            using var output = _statement.CreateRun(token);
            while (sorted.MoveNext(token)) { output.Append(sorted.Value.Span, token); }
            output.Seal(token); sorted.Dispose(); sorter.Dispose();
            Release(grant); grant = 0;
            // The FULL producer no longer needs a sort grant. Later collectors can use
            // the ordinary sorter; already deferred collectors finish on TakeSpilled.
            ReleaseFullDebt();
            SqlHashSpillMetrics.RefreshJoin(_metrics, _statement);
            _observe?.Invoke("join-ordered", output.RecordCount);
            using var outputReader = output.OpenReader(StorageTempSpace.PageSize);
            var bytes = new byte[output.MaximumRecordLength];
            long emitted = 0;
            while (outputReader.TryRead(bytes, out int size, token))
            {
                if (!SqlTempRowCodec.TryDecode(bytes.AsSpan(0, size), _metrics.LargeValueSources, out var row) || row.Length != _width) { Damage(); yield break; }
                if ((emitted++ & 1023) == 0) { _observe?.Invoke("join-unmatched-live", emitted); }
                yield return _keys.UnmatchedRow(row);
            }
        }
        finally { Release(grant + readerBytes); }
    }

    private void CloseCache()
    {
        ClearCandidate();
        _reader?.Dispose(); _reader = null; _buffer = [];
        _oldest = _newest = null;
    }

    private BuildRecord Decode(ReadOnlySpan<byte> bytes)
    {
        if (_reader is not null) { _observe?.Invoke("join-probe-decode", 1); }
        if (bytes.Length <= headerBytes || !SqlTempRowCodec.TryDecode(Unpack(bytes[headerBytes..]), _metrics.LargeValueSources, out var cells))
        { Damage(); return default; }
        long ordinal = BinaryPrimitives.ReadUInt32BigEndian(bytes[4..]);
        int storedHash = BinaryPrimitives.ReadInt32BigEndian(bytes);
        int start = BinaryPrimitives.ReadInt32BigEndian(bytes[9..]);
        if (ordinal >= _count || bytes[8] > 1 || start < 0 || start > _width || cells.Length > _width - start) { Damage(); }
        var row = new object?[_width]; cells.CopyTo(row, start);
        for (int i = 0; i < _keys.InnerOrdinals.Length; i++)
        {
            int at = SqlHashJoinPath.Slot(_keys.InnerOrdinals[i], row.Length);
            if (at < 0 || at >= row.Length || row[at] is { } value && SqlValueComparer.ComparisonFamily(value) != _families[i]) { Damage(); }
        }
        bool valid = _keys.TryHash(row, _keys.InnerOrdinals, out int hash);
        if (valid != (bytes[8] == 1) || hash != storedHash) { Damage(); }
        return new(hash, ordinal, valid, row);
    }
    private byte[] Encode(ReadOnlySpan<object?> row)
    {
        if (!SqlTempRowCodec.TryGetLength(row, out int size) || size + 32L > _bound || !SqlTempRowCodec.TryEncode(row, _metrics, out var bytes))
        { Refuse(); return []; }
        return bytes;
    }

    // Private managed framing compresses repeated four-byte patterns (not SQL values).
    // This keeps booleans and padded normalized frames within the same physical quota
    // across sort and probe. Raw frames gain one marker byte. Admission checks
    // the original exact row codec before packing.
    private static byte[] Pack(byte[] value)
    {
        var scratch = new byte[2 * value.Length + 1]; scratch[0] = 1;
        int used = 1;
        for (int at = 0; at < value.Length;)
        {
            int count = 1;
            while (count < 255 && at + 4 * (count + 1) <= value.Length &&
                value.AsSpan(at, 4).SequenceEqual(value.AsSpan(at + 4 * count, 4))) { count++; }
            if (count >= 2)
            {
                scratch[used++] = 255; scratch[used++] = (byte)count;
                value.AsSpan(at, 4).CopyTo(scratch.AsSpan(used)); used += 4; at += 4 * count;
            }
            else
            {
                byte next = value[at++]; scratch[used++] = next;
                if (next == 255) { scratch[used++] = 0; }
            }
        }
        if (used < value.Length + 1) { return scratch.AsSpan(0, used).ToArray(); }
        var raw = new byte[value.Length + 1]; value.CopyTo(raw, 1); return raw;
    }

    private ReadOnlySpan<byte> Unpack(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes[0] > 1) { Damage(); }
        if (bytes[0] == 0) { return bytes[1..]; }
        int length = 0;
        for (int at = 1; at < bytes.Length;)
        {
            if (bytes[at++] != 255) { length++; }
            else
            {
                if (at == bytes.Length) { Damage(); }
                int count = bytes[at++];
                if (count == 0) { length++; }
                else
                {
                    if (count < 2 || bytes.Length - at < 4) { Damage(); }
                    length += 4 * count; at += 4;
                }
            }
            if (length > _bound) { Damage(); }
        }
        // A resident frame can unpack into the idle read destination. During
        // seal, FULL replay or a header-only re-read the source needs its own space.
        Span<byte> output = _buffer.Length >= length && !bytes.Overlaps(_buffer)
            ? _buffer.AsSpan(0, length) : new byte[length];
        int used = 0;
        for (int at = 1; at < bytes.Length;)
        {
            byte next = bytes[at++];
            if (next != 255)
            {
                if (used == output.Length) { Damage(); }
                output[used++] = next; continue;
            }
            if (at == bytes.Length) { Damage(); }
            int count = bytes[at++];
            if (count == 0)
            {
                if (used == output.Length) { Damage(); }
                output[used++] = 255; continue;
            }
            if (count < 2 || bytes.Length - at < 4 || output.Length - used < 4 * count) { Damage(); }
            for (int i = 0; i < count; i++) { bytes.Slice(at, 4).CopyTo(output[used..]); used += 4; }
            at += 4;
        }
        return output[..used];
    }
    private void ValidateKeys(object?[] row, int[] ordinals)
    {
        for (int i = 0; i < ordinals.Length; i++)
        {
            if (row[SqlHashJoinPath.Slot(ordinals[i], row.Length)] is not { } value) { continue; }
            byte family = SqlValueComparer.ComparisonFamily(value);
            if (family == 0 || _families[i] != 0 && _families[i] != family) { Refuse(); }
            _families[i] = family;
        }
    }
    private void Reserve(long bytes) { _metrics.ReserveHashMemory(bytes, _budget); _reserved += bytes; }
    private void Release(long bytes) { _metrics.ReleaseHashMemory(bytes); _reserved -= bytes; }
    private void Refuse() => throw SqlExecutionException.StatementMemoryBudget(_budget);
    private void ReleaseFullDebt()
    { if (_fullDebt) { _fullDebt = false; _counters.EndFullJoin(); } }
    private static void Damage() => throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);
    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _counters.RemoveOptionalArena(this);
        SqlHashSpillMetrics.RefreshJoin(_metrics, _statement);
        CloseCache(); _directory = []; _matched = [];
        _metrics.ReleaseHashMemory(_reserved); _reserved = 0;
        ReleaseFullDebt();
        try { _sorter?.Dispose(); }
        catch (AggregateException error) { SqlHashSpillMetrics.JoinCleanup(_metrics, error); }
        try { _index?.Dispose(); }
        catch (StorageTempException error) { SqlHashSpillMetrics.JoinCleanup(_metrics, error); }
        try { _prefix?.Dispose(); }
        catch (StorageTempException error) { SqlHashSpillMetrics.JoinCleanup(_metrics, error); }
        SqlHashSpillMetrics.RefreshJoin(_metrics, _statement);
    }
    internal record struct Chunk(uint FirstHash, uint LastHash, long Position, int First, ushort Count,
        ushort Size, long Decoded, ulong Checksum)
    {
        [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
        internal CachedChunk? Cached;
    }
    internal readonly record struct BuildRecord(int Hash, long Ordinal, bool Valid, object?[] Row);

    [System.Diagnostics.DebuggerDisplay("Cached join chunk")]
    [System.Diagnostics.DebuggerTypeProxy(typeof(CachedChunk.DebugView))]
    internal sealed class CachedChunk
    {
        internal int Index;
        internal CachedChunk? Previous;
        internal CachedChunk? Next;
        internal bool HeadersOnly;
        private byte[] _data = [];

        internal void Reset(int index, int capacity, long charge, bool headersOnly)
        {
            Index = index; HeadersOnly = headersOnly;
            if (_data.Length < capacity + 4 || _data.Length > charge + 4)
            {
                _data = []; // Release the evicted buffer before spending the incoming charge.
                _data = new byte[capacity + 4];
            }
        }

        // Replace the run lengths with start offsets and one end sentinel.
        private Span<int> Offsets => MemoryMarshal.Cast<byte, int>(_data);
        internal int Store(int index, int at, ReadOnlySpan<byte> record)
        {
            int size = HeadersOnly ? headerBytes + sizeof(ulong) : record.Length;
            if (size > _data.Length - at) { Damage(); }
            Offsets[index] = at;
            if (HeadersOnly)
            {
                record[..headerBytes].CopyTo(_data.AsSpan(at));
                BinaryPrimitives.WriteUInt64LittleEndian(_data.AsSpan(at + headerBytes), HashRecord(hashSeed, record));
            }
            else { record.CopyTo(_data.AsSpan(at)); }
            Offsets[index + 1] = at + size;
            return at + size;
        }

        internal ReadOnlySpan<byte> Record(int index)
        {
            int start = Offsets[index];
            return _data.AsSpan(start, Offsets[index + 1] - start);
        }

        internal bool Matches(int index, uint hash)
        {
            int start = Offsets[index];
            return _data[start + 8] == 1 && BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(start)) == hash;
        }
        private sealed class DebugView { public DebugView(CachedChunk target) { } }
    }
    private sealed class DebugView { public DebugView(SqlHashJoinSpill target) { } }
}
