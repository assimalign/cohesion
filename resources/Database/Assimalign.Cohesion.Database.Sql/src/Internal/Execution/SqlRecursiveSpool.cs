using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Working generations and independent demand-driven CTE readers name contiguous ranges
// of the same arrival-ordered table. Prefix readers let a suspended consumer revisit
// an older generation without forcing the producer, even when its current page is open.
[DebuggerDisplay("SQL recursive spool")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlRecursiveSpool : IDisposable
{
    private readonly SqlStatementMetrics _metrics;
    private readonly SqlDatabaseSession _owner;
    private readonly SqlExecutionException _refusal;
    private readonly long _budget;
    private readonly CancellationToken _token;
    private readonly SqlPlan _plan;
    private readonly StorageTempStatement _statement;
    private readonly SqlSpillLifetime _attachment;
    private readonly StorageTempRun _rows;
    private readonly StorageTempRun? _positions;
    private StorageTempRunReader? _rowReader;
    private StorageTempRunReader? _indexReader;
    private long _readable;
    private long _readEnd;
    private long _physical;
    private long _maximumDecoded;
    private long _reserved;
    private byte[] _buffer = [];
    private bool _transferred;
    private bool _disposed;
    internal SqlSpillHashSet? Seen { get; private set; }
    internal long Count => _rows.RecordCount;

    internal SqlRecursiveSpool(SqlStatementMetrics metrics, SqlDatabaseSession owner, SqlPlan plan,
        bool indexed, long budget, SqlExecutionException refusal, CancellationToken token)
    {
        _metrics = metrics; _owner = owner; _plan = plan; _budget = budget; _refusal = refusal; _token = token;
        _statement = SqlHashSpillMetrics.JoinTemp(metrics, owner, reportJoin: false);
        _attachment = SqlSpillLifetime.AttachStatement(owner, _statement);
        try
        {
            _rows = _statement.CreateRun(token);
            if (indexed) { _positions = _statement.CreateRun(token); }
        }
        catch { Dispose(); throw; }
    }

    internal void MigrateSeen(HashSet<object?[]> rows, Action release)
    {
        // The old hash table can fill the grant itself. Stage its already-evaluated
        // keys once and release it before the disk index reserves its merge pages.
        using var keys = _statement.CreateRun(_token);
        foreach (var row in rows)
        {
            _maximumDecoded = Math.Max(_maximumDecoded, SqlTempRowCodec.DecodedBytes(row));
            EncodeAndAppend(keys, row);
        }
        var comparer = rows.Comparer;
        release();
        rows.Clear();
        rows.TrimExcess();
        keys.Seal(_token);
        if (keys.MaximumRecordLength > SqlTempRowCodec.InitialBufferBytes) { AdmitWorkspace(); }
        Seen = new SqlSpillHashSet(_statement, _metrics, comparer, _token, _budget);
        using var reader = keys.OpenReader(StorageTempSpace.PageSize);
        while (reader.TryRead(_buffer, out int size, _token))
        {
            if (!SqlTempRowCodec.TryDecode(_buffer.AsSpan(0, size), _metrics.LargeValueSources, out var row)) { throw Damage(); }
            Seen.AppendDistinct(row);
        }
    }

    internal bool Admit(object?[] row) => Seen?.Add(row) ?? true;

    internal void Validate(object?[] row)
    {
        _token.ThrowIfCancellationRequested();
        if (!SqlTempRowCodec.TryGetSpillLength(row, _metrics, _budget, out int bytes))
        { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        if (WorkspaceBytes(bytes, SqlTempRowCodec.DecodedBytes(row)) > _budget)
        { throw SqlExecutionException.SpillRowBudget(bytes, _budget); }
    }

    internal void Append(object?[] row)
    {
        Validate(row);
        long decoded = SqlTempRowCodec.DecodedBytes(row);
        if (_positions is not null)
        {
            Span<byte> address = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(address, _rows.Position);
            long before = _statement.PhysicalBytes;
            try { _positions.Append(address, _token); }
            finally { _physical += _statement.PhysicalBytes - before; }
        }
        _maximumDecoded = Math.Max(_maximumDecoded, decoded);
        EncodeAndAppend(_rows, row);
        SqlRowCollector.ObserveBuffer?.Invoke("recursive-append", row);
    }

    private void EncodeAndAppend(StorageTempRun run, object?[] row)
    {
        SqlTempRowCodec.TryGetLength(row, out int size);
        if (_reserved != 0) { ReserveWorkspace(Math.Max(_buffer.Length, size), _maximumDecoded); }
        if (_buffer.Length < size) { _buffer = new byte[size]; }
        if (!SqlTempRowCodec.TryWrite(row, _metrics, _buffer, out size)) { throw SqlExecutionException.StatementMemoryBudget(_budget); }
        long before = _statement.PhysicalBytes;
        try { run.Append(_buffer.AsSpan(0, size), _token); }
        finally { _physical += _statement.PhysicalBytes - before; }
    }

    // Charge after the refused prefix drains. During that transfer its old ledger
    // remains live and one pair of writers plus the current encoding overlap it.
    internal void AdmitWorkspace() => ReserveWorkspace(_buffer.Length, _maximumDecoded);

    private void ReserveWorkspace(int recordBytes, long decoded)
    {
        long bytes = WorkspaceBytes(recordBytes, decoded);
        if (bytes <= _reserved) { return; }
        _metrics.ReservePlainSelectMemory(bytes - _reserved, _budget);
        _reserved = bytes;
    }

    private long WorkspaceBytes(int recordBytes, long decoded)
        => (_positions is null ? 1L : 4L) * StorageTempSpace.PageSize + 2048 + recordBytes + 2 * decoded;

    internal object?[] Read(long ordinal)
    {
        try
        {
            if (_rowReader is null || ordinal >= _readable)
            {
                _rowReader?.Dispose(); _indexReader?.Dispose();
                _rowReader = _rows.OpenPrefixReader(StorageTempSpace.PageSize);
                _indexReader = _positions!.OpenPrefixReader(StorageTempSpace.PageSize);
                _readable = _rows.RecordCount;
                _readEnd = _rows.Position;
            }
            Span<byte> address = stackalloc byte[sizeof(long)];
            _indexReader!.SeekFixedRecord(ordinal);
            if (!_indexReader.TryRead(address, out int length, _token) || length != sizeof(long)) { throw Damage(); }
            long position = BinaryPrimitives.ReadInt64LittleEndian(address);
            if (position < 0 || position >= _readEnd) { throw Damage(); }
            _rowReader.Seek(position);
            if (!_rowReader.TryRead(_buffer, out length, _token) || !SqlTempRowCodec.TryDecode(_buffer.AsSpan(0, length), _metrics.LargeValueSources, out var row))
            { throw Damage(); }
            return row;
        }
        catch (StorageTempException failure) { throw Preserve(failure); }
        catch (SqlExecutionException failure) { throw Preserve(failure); }
    }

    internal void FrontierReady() => SqlRowCollector.ObserveSpill?.Invoke("recursive-sealed");

    internal DatabaseResultSet Take(IReadOnlyList<DatabaseColumn> columns, bool windowInput)
    {
        _rows.Seal(_token); FrontierReady();
        DatabaseResultSet result;
        if (windowInput)
        {
            result = new SqlWindowInputSpool(_metrics, _budget, _statement, _rows, _maximumDecoded, _rows.RecordCount, _refusal);
        }
        else
        {
            SqlSortSpillMetrics.RecordOutput(_metrics, _statement);
            var spilled = new SqlSpilledResultSet(columns, _statement, _rows, 0, -1, _owner, _budget,
                _maximumDecoded, _metrics.LargeValueSources, ownsStatement: false, internalResult: _metrics.IsInternalResult);
            spilled.CaptureMetrics(_metrics);
            result = spilled;
        }
        _transferred = true;
        return result;
    }

    internal SqlExecutionException Preserve(Exception failure)
    {
        if (SqlOperatorSpillRefusal.RowFailure(_metrics, failure) is { } rowFailure) { return rowFailure; }
        if (!ReferenceEquals(failure, _refusal)) { _refusal.Data[nameof(SqlRecursiveSpool)] = failure; }
        return _refusal;
    }

    private static SqlExecutionException Damage()
        => new(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged);

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        long bytes = _physical + (Seen?.GrowingPhysicalBytes ?? 0);
        if (_positions is not null && bytes > 0)
        { SqlIndexedSpillMetrics.Record(_metrics, _plan, bytes, Seen?.Partitions ?? 1, Math.Max(1, Seen?.Passes ?? 0)); }
        _buffer = [];
        try { _rowReader?.Dispose(); _indexReader?.Dispose(); Seen?.Dispose(); }
        catch (Exception failure) when (failure is StorageTempException or AggregateException)
        { SqlHashSpillMetrics.JoinCleanup(_metrics, Preserve(failure)); }
        finally
        {
            try { Close(_positions); }
            finally
            {
                try { if (!_transferred) { Close(_rows); } }
                finally
                {
                    _metrics.ReleasePlainSelectMemory(_reserved);
                    _attachment.DetachStatement(_statement);
                }
            }
        }
    }

    private void Close(StorageTempRun? run)
    {
        try { run?.Dispose(); }
        catch (StorageTempException failure) { SqlHashSpillMetrics.JoinCleanup(_metrics, Preserve(failure)); }
    }

    private sealed class DebugView { public DebugView(SqlRecursiveSpool target) { } }
}
