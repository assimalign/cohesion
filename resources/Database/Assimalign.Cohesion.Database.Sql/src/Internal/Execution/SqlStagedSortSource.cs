using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// A staged root must finish its predicates before evaluating keys/volatile projections.
// This input-order run preserves that boundary when its source list refuses admission.
[System.Diagnostics.DebuggerDisplay("SQL staged sort source")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlStagedSortSource.DebugView))]
internal sealed class SqlStagedSortSource : IDisposable
{
    internal const long WriterBytes = 8704;
    internal const long OperatorBytes = 1280;
    private readonly StorageTempRun _run;
    private readonly int _bound;
    private readonly long _budget;
    private readonly SqlStatementMetrics _metrics;
    private bool _transferred;
    private readonly bool _sharedStatement;
    private long _writerBytes;
    private long _operatorBytes;
    internal StorageTempStatement Statement { get; }
    internal bool SharedStatement => _sharedStatement;
    internal SqlDatabaseSession Owner { get; }
    internal long MaximumDecodedRowBytes { get; private set; }
    internal long ReadBufferBytes => StorageTempSpace.PageSize + (long)_run.MaximumRecordLength;
    internal long ReadReservation => ReadBufferBytes + (_sharedStatement ? 256 + 2 * MaximumDecodedRowBytes : 0);

    internal SqlStagedSortSource(SqlDatabaseSession owner, SqlStatementMetrics metrics, long budget, long grant, bool sequential = false)
    {
        System.Diagnostics.Debug.Assert(SqlHashSpillMetrics.For(metrics)?.HasOptionalArenas != true);
        if (!metrics.IsInternalResult) { SqlSpillLifetime.CheckCapacity(owner); }
        Owner = owner; _metrics = metrics; _budget = budget;
        // A join buffer is read in insertion order. It needs no sixteen-way
        // merge arena alongside the active hash cache and its decode scratch.
        _bound = SqlTempSort.Bound(grant, 2);
        if (grant < 65536 || !sequential && SqlTempSort.Bound(grant) < 16) { Refuse(); }
        var shared = metrics.IsStageResult ? SqlHashSpillMetrics.JoinTemp(metrics, owner) : SqlHashSpillMetrics.For(metrics)?.JoinStatement;
        _sharedStatement = shared is not null;
        Statement = shared ?? owner.Database.Engine.TempSpace!.CreateStatement(owner.Database.Engine.StatementTempSpaceQuota);
        try { _run = Statement.CreateRun(); }
        catch (StorageTempException exception)
        { var failure = SqlSpilledResultSet.Translate(exception); if (!_sharedStatement) { SqlSpilledResultSet.ReleaseAfterFailure(Statement, failure); } throw failure; }
        catch (Exception exception) { if (!_sharedStatement) { SqlSpilledResultSet.ReleaseAfterFailure(Statement, exception); } throw; }
    }
    // Rows that still wait for their projection leave the ledger one by one after the first
    // write. The file counts on their bytes as it counts on those of the rows that it takes.
    internal static void Add(List<object?[]> rows, object?[]? row, ref SqlSelectMemory memory,
        SqlStatementMetrics metrics, long budget, SqlDatabaseSession owner, CancellationToken token, bool sequential = false, long waiting = 0)
    {
        if (memory.Spool is SqlStagedSortSource existing) { if (row is not null) { existing.Append(row, token); } return; }
        var source = new SqlStagedSortSource(owner, metrics, budget, budget - metrics.HashMemoryBytes + memory.Bytes + waiting, sequential);
        try
        {
            for (int i = 0; i < rows.Count; i++)
            {
                source.Append(rows[i], token);
                long bytes = memory.RemoveRow(rows[i]); rows[i] = [];
                metrics.ReleasePlainSelectMemory(bytes); memory.Bytes -= bytes;
            }
            rows.Clear(); rows.Capacity = 0; memory.Clear();
            source.ReserveWriter();
            SqlRowCollector.ObserveSpill?.Invoke("staged-drained");
            if (row is not null) { source.Append(row, token); }
            memory.Spool = source;
        }
        catch (Exception exception) { source.DisposeAfterFailure(exception); throw; }
    }
    internal void Append(object?[] row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SqlTempRowCodec.TryGetSpillLength(row, _metrics, _budget, out int length) || length + 16L > _bound || !SqlTempRowCodec.TryEncode(row, _metrics, out var bytes)) { Refuse(); return; }
        MaximumDecodedRowBytes = Math.Max(MaximumDecodedRowBytes, SqlTempRowCodec.DecodedBytes(row));
        try { _run.Append(bytes, token); }
        catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
    }
    internal void Seal(CancellationToken token)
    {
        try { _run.Seal(token); }
        catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
        finally { ReleaseWriter(); }
        if (_sharedStatement) { SqlHashSpillMetrics.RefreshJoin(_metrics, Statement); }
    }
    internal void ReserveWriter()
    {
        if (!_sharedStatement) { return; }
        if (_operatorBytes == 0)
        { _metrics.ReservePlainSelectMemory(OperatorBytes, _budget); _operatorBytes = OperatorBytes; }
        if (_writerBytes != 0) { return; }
        _metrics.ReservePlainSelectMemory(WriterBytes, _budget);
        _writerBytes = WriterBytes;
    }
    private void ReleaseWriter()
    { _metrics.ReleasePlainSelectMemory(_writerBytes); _writerBytes = 0; }
    internal void ReleaseOperator()
    { _metrics.ReleasePlainSelectMemory(_operatorBytes); _operatorBytes = 0; }
    internal IEnumerable<object?[]> Read(CancellationToken token)
    {
        long reservation = ReadReservation;
        _metrics.ReservePlainSelectMemory(reservation, _budget);
        try
        {
            using var reader = _run.OpenReader(StorageTempSpace.PageSize);
            var bytes = new byte[_run.MaximumRecordLength];
            while (ReadNext(reader, bytes, token, out int length))
            {
                if (!SqlTempRowCodec.TryDecode(bytes.AsSpan(0, length), _metrics.LargeValueSources, out var row))
                { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
                yield return row;
            }
        }
        finally { _metrics.ReleasePlainSelectMemory(reservation); }
    }
    private static bool ReadNext(StorageTempRunReader reader, byte[] bytes, CancellationToken token, out int length)
    {
        try { return reader.TryRead(bytes, out length, token); }
        catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
    }
    internal void Transfer()
    {
        try { _run.Dispose(); _transferred = true; }
        catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
        finally { ReleaseOperator(); }
    }
    internal StorageTempRun TransferOutput() { _transferred = true; ReleaseOperator(); return _run; }
    internal static void Release(ref SqlSelectMemory memory, Exception? failure = null)
    {
        if (memory.Spool is not SqlStagedSortSource source) { return; }
        memory.Spool = null;
        if (failure is null) { source.Dispose(); }
        else { source.DisposeAfterFailure(failure); }
    }
    internal void DisposeAfterFailure(Exception failure)
    {
        try { Dispose(); }
        catch (SqlExecutionException cleanup) { failure.Data[nameof(SqlStagedSortSource)] = cleanup; }
    }
    public void Dispose()
    {
        try { if (!_transferred) { if (_sharedStatement) { _run.Dispose(); } else { Statement.Dispose(); } } }
        catch (StorageTempException exception) { throw SqlSpilledResultSet.Translate(exception); }
        catch (AggregateException exception) { throw SqlSpilledResultSet.TranslateCleanup(exception); }
        finally { ReleaseWriter(); ReleaseOperator(); }
    }
    private void Refuse() => throw SqlExecutionException.StatementMemoryBudget(_budget);
    private sealed class DebugView { public DebugView(SqlStagedSortSource target) { } }
}
