using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// An internal stage handoff, never a client result or a relation cache. Only the
// refused input owner creates one; its runs share the outer statement's quota.
[System.Diagnostics.DebuggerDisplay("SQL window input stage")]
[System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlWindowInputSpool : DatabaseResultSet, IDisposable
{
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly StorageTempRun? _run;
    private readonly StorageTempSortReader? _sorted;
    private readonly StorageTempStatement _statement;
    private byte[]? _scratch;
    private long _maximumDecoded;
    // What the rows need at least when a window reads them back into memory, or null.
    private long? _returningBytes;
    private bool _sealed;
    private IReadOnlyList<DatabaseColumn> _columns = [];
    internal long Count { get; private set; }
    internal SqlExecutionException? Refusal { get; set; }
    internal StorageTempStatement Statement => _statement;

    internal SqlWindowInputSpool(SqlStatementMetrics metrics, long budget, SqlDatabaseSession owner, CancellationToken token)
    {
        _metrics = metrics; _budget = budget;
        _statement = SqlHashSpillMetrics.JoinTemp(metrics, owner);
        _run = _statement.CreateRun(token);
    }

    internal SqlWindowInputSpool(SqlStatementMetrics metrics, long budget, StorageTempStatement statement, CancellationToken token)
    {
        _metrics = metrics; _budget = budget; _statement = statement;
        _run = statement.CreateRun(token);
    }

    internal SqlWindowInputSpool(SqlStatementMetrics metrics, long budget, StorageTempStatement statement,
        StorageTempSortReader sorted, long maximumDecoded, long count)
    {
        _metrics = metrics; _budget = budget; _statement = statement; _sorted = sorted;
        _maximumDecoded = maximumDecoded; Count = count; _sealed = true;
    }

    internal SqlWindowInputSpool(SqlStatementMetrics metrics, long budget, StorageTempStatement statement,
        StorageTempRun run, long maximumDecoded, long count, SqlExecutionException refusal)
    {
        _metrics = metrics; _budget = budget; _statement = statement; _run = run;
        _maximumDecoded = maximumDecoded; Count = count; _sealed = true; Refusal = refusal;
    }

    // Keep the fitting admission exactly where it was. Retain is atomic, so a
    // refused row owns no partial references when the handoff drains the list.
    internal static bool Retain(List<object?[]> rows, object?[] row, SqlWindowMemory? memory, SqlStatementMetrics? metrics,
        long budget, SqlDatabaseSession? owner, CancellationToken token, ref SqlWindowInputSpool? input)
    {
        if (memory is null) { return false; }
        if (input is not null) { input.Append(row, token); return true; }
        try
        {
            if (memory is SqlWindowMemory.Positional { Active: true } positional)
            { positional.RetainInput(rows, row, owner is not null, token); }
            else { memory.Retain(row); }
            return false;
        }
        catch (SqlExecutionException failure) when (owner is not null && IsMemoryRefusal(failure))
        {
            // Rows that come back fit only when the operators below the window give memory back until then.
            bool returns = memory is SqlWindowMemory.Stage { ReadsInputBack: true };
            if (returns && memory.OtherBytes == 0) { throw; }
            if (memory is SqlWindowMemory.Stage stage) { stage.RecordSpillRefusal(failure); }
            SqlWindowInputSpool? spool = null;
            try
            {
                spool = new SqlWindowInputSpool(metrics!, budget, owner, token) { Refusal = failure, _returningBytes = returns ? 0 : null };
                // Transfer each row out of the retiring list before charging
                // any growth of the single writer buffer.
                for (int i = 0; i < rows.Count; i++)
                {
                    var buffered = rows[i];
                    rows[i] = [];
                    memory.ReleaseRow(buffered);
                    spool.Append(buffered, token);
                    SqlRowCollector.ObserveBuffer?.Invoke("window-drain", buffered);
                }
                rows.Clear(); rows.Capacity = 0;
                if (memory is SqlWindowMemory.Positional { Active: true } positional) { positional.ReleaseList(); }
                spool.Append(row, token);
                input = spool;
                return true;
            }
            catch (StorageTempException temp) when (temp.Code is StorageTempException.EngineQuotaCode or StorageTempException.StatementQuotaCode or StorageTempException.FreeSpaceCode)
            {
                spool?.Dispose();
                if (SqlOperatorSpillRefusal.RowFailure(metrics!, temp) is { } rowFailure) { throw rowFailure; }
                failure.Data[nameof(SqlWindowInputSpool)] = temp; ExceptionDispatchInfo.Throw(failure); throw;
            }
            catch { spool?.Dispose(); throw; }
        }
    }

    internal static bool IsMemoryRefusal(SqlExecutionException failure)
        => failure.Diagnostics[0].Code is "CS05079" or SqlExecutionException.StatementMemoryBudgetCode;

    internal SqlWindowInputSpool Take(IReadOnlyList<DatabaseColumn> columns)
    {
        _columns = columns;
        return this;
    }

    internal void Append(object?[] row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int size = SqlTempRowCodec.WriteSpillRow(row, ref _scratch, _metrics, _budget, out long decoded, reserveGrowth: true);
        _run!.Append(_scratch.AsSpan(0, size), token);
        _maximumDecoded = Math.Max(_maximumDecoded, decoded); Count++;
        if (_returningBytes is not { } returning) { return; }
        // The window will not have room for these rows. The rest of the input changes nothing.
        _returningBytes = returning += SqlWindowMemory.LeastRowBytes(row);
        if (returning > _budget) { ExceptionDispatchInfo.Throw(Refusal!); }
    }

    internal void Seal(CancellationToken token, bool releaseWriter = false)
    {
        if (_sealed) { return; }
        _run!.Seal(token); _sealed = true;
        if (releaseWriter || _scratch?.Length > SqlTempRowCodec.InitialBufferBytes) { ReleaseWriter(); }
        SqlHashSpillMetrics.RefreshJoin(_metrics, _statement);
        SqlSortSpillMetrics.RecordOutput(_metrics, _statement);
        SqlRowCollector.ObserveSpill?.Invoke("window-input");
    }

    internal long ReadBytes => (_sorted?.BufferBytes ?? StorageTempSpace.PageSize + (long)_run!.MaximumRecordLength) + 256L + 2 * _maximumDecoded;

    internal IEnumerable<object?[]> Read(CancellationToken token, bool keepRun = false)
    {
        Seal(token, releaseWriter: keepRun);
        long readBytes = ReadBytes;
        _metrics.ReservePlainSelectMemory(readBytes, _budget);
        try
        {
            if (_sorted is not null)
            {
                while (_sorted.MoveNext(token)) { yield return Decode(_sorted.Value.Span); }
            }
            else
            {
                using var reader = _run!.OpenReader(StorageTempSpace.PageSize);
                var buffer = new byte[_run.MaximumRecordLength];
                while (reader.TryRead(buffer, out int size, token)) { yield return Decode(buffer.AsSpan(0, size)); }
            }
        }
        finally
        {
            // A stage run is consumed once. Its merge workspace must die while its
            // reservation is still held, before a successor sort or DISTINCT reserves.
            try { if (!keepRun || _sorted is not null) { Dispose(); } }
            finally { _metrics.ReleasePlainSelectMemory(readBytes); }
        }
    }

    private object?[] Decode(ReadOnlySpan<byte> encoded)
    {
        if (!SqlTempRowCodec.TryDecode(encoded, _metrics.LargeValueSources, out var row))
        { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
        SqlRowCollector.ObserveBuffer?.Invoke("window-decoded", row);
        return row;
    }

    private void ReleaseWriter()
    {
        if (_scratch is { Length: > SqlTempRowCodec.InitialBufferBytes })
        { _metrics.ReleasePlainSelectMemory(_scratch.Length - SqlTempRowCodec.InitialBufferBytes); }
        _scratch = null;
    }

    // Storage counts a failed close and attempts every release. A consumed stage
    // cannot turn an already computed outcome into a cleanup failure.
    public void Dispose()
    {
        ReleaseWriter();
        try { _run?.Dispose(); _sorted?.Dispose(); }
        catch (AggregateException) { }
        catch (StorageTempException) { }
    }
    public override DatabaseResultStatus Status => DatabaseResultStatus.Success;
    public override long AffectedCount => -1;
    public override IReadOnlyList<Diagnostic> Diagnostics => [];
    public override IReadOnlyList<DatabaseColumn> Columns => _columns;
    public override async IAsyncEnumerable<DatabaseRow> GetRowsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var row in Read(cancellationToken)) { yield return new SqlMaterializedRow(row); }
        await Task.CompletedTask.ConfigureAwait(false);
    }
    public override ValueTask DisposeAsync() { Dispose(); return default; }

    private sealed class DebugView
    {
        private readonly SqlWindowInputSpool _value;
        public DebugView(SqlWindowInputSpool value) { _value = value; }
        public DatabaseResultStatus Status => _value.Status;
        public long AffectedCount => _value.AffectedCount;
        public IReadOnlyList<DatabaseColumn> Columns => _value.Columns;
        public IReadOnlyList<Diagnostic> Diagnostics => _value.Diagnostics;
    }
}
