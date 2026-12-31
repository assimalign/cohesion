using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Both runs belong to the outer statement. Fixed-width index records contain only
// positions supplied by Storage. Decoded neighbors occupy a bounded, optional ring.
[DebuggerDisplay("SQL window partition spool")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlWindowPartitionSpool : IDisposable
{
    private readonly SqlStatementMetrics _metrics;
    private readonly StorageTempStatement _statement;
    private readonly long _budget;
    private readonly CancellationToken _token;
    private readonly StorageTempRun _rows;
    private readonly StorageTempRun _positions;
    private StorageTempRunReader? _rowReader;
    private StorageTempRunReader? _positionReader;
    private SqlWindowPartitionSpool? _currentMapReader;
    private byte[] _buffer = [];
    private long _maximumDecoded;
    private long _reserved;
    private int _nextIndex;
    private bool _map;
    private (int Index, object?[]? Row)[] _neighbors = [];
    private bool _disposed;

    internal int Count => (int)_rows.RecordCount;
    internal long MaximumDecodedBytes => _maximumDecoded;
    internal long RunsCreated { get; private set; } = 2;
    internal int MergePasses { get; private set; }
    private const long handleBytes = 2048;

    internal SqlWindowPartitionSpool(StorageTempStatement statement, SqlStatementMetrics metrics, long budget,
        CancellationToken token)
    {
        _statement = statement;
        _metrics = metrics;
        _budget = budget;
        _token = token;
        // Two run writers become two single-page readers at Seal. Include stream,
        // handle, cursor and quota registry overhead throughout the ownership interval.
        Reserve(2L * StorageTempSpace.PageSize + handleBytes);
        try
        {
            _rows = statement.CreateRun(token);
            _positions = statement.CreateRun(token);
        }
        finally
        {
            if (_positions is null)
            {
                CloseRun(_rows);
                _metrics.ReleasePlainSelectMemory(_reserved);
            }
        }
    }

    internal SqlWindowPartitionSpool CreateMapRun()
    {
        var run = new SqlWindowPartitionSpool(_statement, _metrics, _budget, _token) { _map = true };
        RunsCreated += run.RunsCreated;
        return run;
    }

    internal void ReserveMapMemory(long bytes) => _metrics.ReservePlainSelectMemory(bytes, _budget);
    internal void ReleaseMapMemory(long bytes) => _metrics.ReleasePlainSelectMemory(bytes);
    internal void RecordMapMerge() => MergePasses++;

    // Deque slots are optional. Leave working space for the frame and sparse map
    // readers when the remaining statement grant is tight.
    internal bool TryReserveDequeMemory(long bytes)
    {
        if (bytes > _metrics.AvailableWithSeenWorkspace(_budget) / 8) { return false; }
        ReserveMapMemory(bytes);
        return true;
    }

    internal void SelectMapReader(SqlWindowPartitionSpool? run)
    {
        if (ReferenceEquals(_currentMapReader, run)) { return; }
        _currentMapReader?.SuspendReads();
        _currentMapReader = run;
    }

    internal void Append(object?[] record)
    {
        _token.ThrowIfCancellationRequested();
        if (!SqlTempRowCodec.TryGetSpillLength(record, _metrics, _budget, out int size)) { throw SqlTempRowCodec.EncodingRefusal(_budget); }
        if (Count == int.MaxValue)
        {
            throw SqlExecutionException.StatementMemoryBudget(_budget);
        }
        if (size > _buffer.Length)
        {
            int capacity = Math.Max(size, 2 * Math.Min(SqlTempRowCodec.InitialBufferBytes / 2, _buffer.Length));
            Reserve(32L + capacity);
            long prior = _buffer.Length == 0 ? 0 : 32L + _buffer.Length;
            _buffer = new byte[capacity];
            _metrics.ReleasePlainSelectMemory(prior);
            _reserved -= prior;
        }
        if (!SqlTempRowCodec.TryWrite(record, _metrics, _buffer, out size)) { throw SqlTempRowCodec.EncodingRefusal(_budget); }
        Span<byte> position = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(position, _rows.Position);
        _rows.Append(_buffer.AsSpan(0, size), _token);
        _positions.Append(position, _token);
        _maximumDecoded = Math.Max(_maximumDecoded, SqlTempRowCodec.DecodedBytes(record));
    }

    internal void Seal()
    {
        _rows.Seal(_token);
        _positions.Seal(_token);
        SuspendReads();
    }

    // Sealed runs in an aggregate map can remain dormant without reader pages.
    // The next lookup charges and opens just the run it actually searches.
    internal void SuspendReads()
    {
        _rowReader?.Dispose();
        _positionReader?.Dispose();
        _rowReader = null;
        _positionReader = null;
        _neighbors = [];
        _buffer = [];
        _metrics.ReleasePlainSelectMemory(_reserved - handleBytes);
        _reserved = handleBytes;
    }

    private void OpenRowReader()
    {
        // Allow an in-flight row and a second decoded row for comparing/navigating.
        Reserve(StorageTempSpace.PageSize + 32L + _rows.MaximumRecordLength + 2 * _maximumDecoded);
        _buffer = new byte[_rows.MaximumRecordLength];
        _rowReader = _rows.OpenReader(StorageTempSpace.PageSize);
        _nextIndex = 0;
    }

    // Sequential scans and sparse aggregate maps need no cache. At the first
    // seek, admit a small ring alongside both readers. Leave room for frame state.
    private void OpenNeighbors()
    {
        if (_map) { return; }
        long available = (_budget - _metrics.HashMemoryBytes) / 16;
        for (int count = 8; count >= 2; count >>= 1)
        {
            long bytes = 24L + count * (16L + _maximumDecoded);
            if (bytes > available) { continue; }
            Reserve(bytes);
            _neighbors = new (int, object?[]?)[count];
            return;
        }
    }

    internal object?[] Read(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        _token.ThrowIfCancellationRequested();
        if (_neighbors.Length != 0)
        {
            var cached = _neighbors[index & (_neighbors.Length - 1)];
            if (cached.Index == index && cached.Row is not null) { return cached.Row; }
        }
        if (_rowReader is null) { OpenRowReader(); }
        if (index != _nextIndex)
        {
            if (_positionReader is null)
            {
                Reserve(StorageTempSpace.PageSize);
                _positionReader = _positions.OpenReader(StorageTempSpace.PageSize);
                OpenNeighbors();
            }
            Span<byte> address = stackalloc byte[sizeof(long)];
            _positionReader.SeekFixedRecord(index);
            if (!_positionReader.TryRead(address, out int length, _token) || length != sizeof(long))
            {
                throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);
            }
            long position = BinaryPrimitives.ReadInt64LittleEndian(address);
            if (position < 0 || position >= _rows.Position)
            {
                throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);
            }
            _rowReader!.Seek(position);
        }
        if (!_rowReader!.TryRead(_buffer, out int size, _token) || !SqlTempRowCodec.TryDecode(_buffer.AsSpan(0, size), _metrics.LargeValueSources, out var row))
        {
            throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);
        }
        _nextIndex = index + 1;
        if (_neighbors.Length != 0) { _neighbors[index & (_neighbors.Length - 1)] = (index, row); }
        SqlRowCollector.ObserveBuffer?.Invoke("window-partition-read", row);
        return row;
    }

    private void Reserve(long bytes)
    {
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        _reserved += bytes;
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        _neighbors = [];
        _buffer = [];
        _rowReader?.Dispose();
        _positionReader?.Dispose();
        CloseRun(_rows);
        CloseRun(_positions);
        _metrics.ReleasePlainSelectMemory(_reserved);
    }

    // Storage records close failures. As with the input stage, the initiating
    // refusal, cancellation or completed calculation owns the result of the call.
    private static void CloseRun(StorageTempRun? run)
    {
        try { run?.Dispose(); }
        catch (StorageTempException) { }
    }

    private sealed class DebugView
    {
        public DebugView(SqlWindowPartitionSpool target) { }
    }
}
