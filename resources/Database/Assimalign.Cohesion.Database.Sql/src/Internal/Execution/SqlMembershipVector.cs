using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// A slot switches representation only when one of its existing reservations fails.
// Keep the child result and the index build out of each other's working grants.
[DebuggerDisplay("SQL membership vector")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlMembershipVector : IDisposable
{
    private static ConditionalWeakTable<SqlStatementMetrics, HashSet<SqlMembershipVector>>? _active;
    private static ConditionalWeakTable<SqlSpilledResultSet, SqlExecutionException>? _inputs;

    internal static void ObserveInput(DatabaseResult result, SqlStatementMetrics metrics, SqlExecutionException? previous)
    {
        if (result is SqlSpilledResultSet spilled && SqlOperatorSpillRefusal.Latest(metrics) is { } refusal &&
            !ReferenceEquals(previous, refusal))
        {
            var inputs = LazyInitializer.EnsureInitialized(ref _inputs);
            if (!inputs.TryGetValue(spilled, out _)) { inputs.Add(spilled, refusal); }
        }
    }

    internal static SqlExecutionException? InputRefusal(DatabaseResultSet result)
        => result is SqlSpilledResultSet spilled && _inputs?.TryGetValue(spilled, out var refusal) == true ? refusal : null;

    private readonly SqlSubqueryBinding _query;
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly SqlExecutionException _refusal;
    private readonly CancellationToken _token;
    private readonly Collation? _fixedCollation;
    private readonly bool _usesIndex;
    private readonly StorageTempStatement _statement;
    private readonly SqlSpillLifetime _lifetime;
    private StorageTempRun? _input;
    private readonly object?[] _row = new object?[1];
    private byte[]? _scratch;
    private object? _representative;
    private object? _minimum;
    private object? _maximum;
    private bool _hasNull;
    private long _count;
    private int _cleared;
    internal bool OwnsWindowInput { get; set; }
    private bool _disposed;
    private int _maxEncoded;
    private long _maxDecoded;
    private long _bytes;
    private long _reserved;
    private SqlMembershipHashIndex? _index;
    private Dictionary<Collation, SqlMembershipHashIndex>? _deferredIndexes;
    private Dictionary<Collation, (object? Minimum, object? Maximum)>? _deferredExtrema;
    private int _partitions;
    private int _passes;

    internal SqlMembershipVector(SqlSubqueryBinding query, SqlStatementContext statement, long budget,
        SqlExecutionException refusal, CancellationToken token)
    {
        _query = query;
        _metrics = statement.Metrics;
        _budget = budget;
        _refusal = refusal;
        _token = token;
        var quantified = query.UseSite.Comparison as SqlBoundQuantifiedComparison;
        var comparison = quantified?.Collation ?? ((SqlBoundInSubquery)query.UseSite.Comparison!).Collation;
        _fixedCollation = comparison.IsFixed ? comparison.Resolve(null) : null;
        _usesIndex = quantified is null || quantified.Operator == SqlBinaryOperator.Equal && !quantified.All ||
            quantified.Operator == SqlBinaryOperator.NotEqual && quantified.All;
        SqlOperatorSpillRefusal.Record(_metrics, refusal);
        var owner = statement.ExecutionSession!;
        _statement = SqlHashSpillMetrics.JoinTemp(_metrics, owner, reportJoin: false);
        _lifetime = SqlSpillLifetime.AttachStatement(owner, _statement);
        try
        {
            if (_usesIndex || _fixedCollation is null)
            {
                _input = _statement.CreateRun(token);
                _scratch = new byte[SqlTempRowCodec.InitialBufferBytes];
            }
        }
        catch (Exception failure)
        {
            Dispose();
            if (IsSpillFailure(failure)) { Refuse(failure); }
            throw;
        }
    }

    internal static SqlMembershipVector? For(object?[] values)
        => values is [SqlMembershipVector vector] ? vector : null;

    internal static void Validate(object? value, long budget, SqlExecutionException refusal, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (SqlTempRowCodec.TryGetLength([value], out int size))
        {
            if (size > budget) { throw SqlExecutionException.SpillRowBudget(size, budget); }
            return;
        }
        refusal.Data[nameof(SqlMembershipVector)] = SqlTempRowCodec.EncodingRefusal(budget);
        ExceptionDispatchInfo.Throw(refusal);
    }

    // Clear cells without modifying the list while its result enumerator is active.
    // The child keeps its original reservation until the last source row is consumed.
    internal void ClearConsumed(DatabaseResultSet result, SqlWindowMemory? window = null)
    {
        if (result is not SqlMaterializedResultSet materialized) { return; }
        while (_cleared < _count)
        {
            var source = materialized.Rows[_cleared++];
            if (window is not null)
            {
                if (OwnsWindowInput) { window.ReleaseRow(source); }
                // These collectors register each newly projected row with the active
                // window before handing the child result to its adopting consumer.
                if (_query.Query is SqlSelectPlan or SqlSystemViewPlan or SqlConstantPlan) { window.ReleaseRow(source); }
            }
            Array.Clear(source);
        }
    }

    internal void Append(object? value)
    {
        Validate(value, _budget, _refusal, _token);
        _count++;
        _row[0] = value;
        if (value is null) { _hasNull = true; }
        else
        {
            // The materialized column normally has one comparison family. A runtime
            // value outside that family cannot safely be reordered by an index.
            if (_representative is null)
            {
                // Only the first candidate's comparison family is needed at probe.
                // A wide string or byte array must not remain pinned by the raw spool.
                _representative = value switch { string or SqlCharacter => string.Empty, byte[] => Array.Empty<byte>(),
                    SqlJsonbValue => SqlJsonbValue.FromCanonical("null"u8.ToArray()), _ => value };
            }
            else if (SqlValueComparer.ComparisonFamily(_representative) != SqlValueComparer.ComparisonFamily(value))
            { Refuse(SqlExecutionException.StatementMemoryBudget(_budget)); }
            if (_input is not null)
            {
                int size = SqlTempRowCodec.WriteSpillRow(_row, ref _scratch, _metrics, _budget, out long decoded, decodeOverlap: false);
                try
                {
                    long before = _metrics.IsAnalyzing ? _statement.PhysicalBytes : 0;
                    _input.Append(_scratch.AsSpan(0, size), _token);
                    if (_metrics.IsAnalyzing) { _bytes += _statement.PhysicalBytes - before; }
                }
                catch (StorageTempException failure) { Refuse(failure); }
                _maxEncoded = Math.Max(size, _maxEncoded);
                _maxDecoded = Math.Max(_maxDecoded, decoded);
            }
            else { Reduce(value, _fixedCollation!, ref _minimum, ref _maximum); }
        }
        SqlRowCollector.ObserveBuffer?.Invoke("membership-append", value ?? DBNull.Value);
        _row[0] = null;
    }

    internal object?[] Finish()
    {
        try
        {
            long before = _metrics.IsAnalyzing ? _statement.PhysicalBytes : 0;
            _input?.Seal(_token);
            _passes = 1;
            if (_input is not null)
            {
                if (_metrics.IsAnalyzing) { _bytes += _statement.PhysicalBytes - before; }
                // The sequential handoff adds bytes and a pass. Only the hash index partitions the vector.
            }
            _scratch = null;
            _row[0] = null;
            long bytes = 512 + SqlHashJoinTable.ValueBytes(_representative);
            if (!ReferenceEquals(_minimum, _representative)) { bytes += SqlHashJoinTable.ValueBytes(_minimum); }
            if (!ReferenceEquals(_maximum, _minimum) && !ReferenceEquals(_maximum, _representative)) { bytes += SqlHashJoinTable.ValueBytes(_maximum); }
            _metrics.ReservePlainSelectMemory(bytes, _budget);
            _reserved = bytes;
            SqlRowCollector.ObserveSpill?.Invoke("membership-sealed");
            if (_count > 0)
            {
                LazyInitializer.EnsureInitialized(ref _active).GetValue(_metrics, static _ => []).Add(this);
                return [this];
            }
            Dispose();
            return [];
        }
        catch (Exception failure) when (IsSpillFailure(failure)) { Refuse(failure); throw; }
    }

    internal object? Probe(object value, SqlBoundCollation bound, SqlSubqueryValues? frame, SqlBinaryOperator op, bool all)
    {
        if (_representative is null) { return null; }
        var collation = bound.Resolve(frame);
        // Hash misses cannot mask a datatype error that the first non-null candidate
        // would have raised on the ordinary path.
        _ = SqlExpressionEvaluator.Compare(value, _representative, collation);
        bool decisive;
        try
        {
            if (_usesIndex)
            {
                var index = Index(collation);
                decisive = index.Contains(value);
            }
            else
            {
                var (minimum, maximum) = Extrema(collation);
                int low = SqlExpressionEvaluator.Compare(value, minimum!, collation);
                int high = SqlExpressionEvaluator.Compare(value, maximum!, collation);
                bool matches = op switch
                {
                    SqlBinaryOperator.Equal => low == 0 && high == 0,
                    SqlBinaryOperator.NotEqual => low != 0 || high != 0,
                    SqlBinaryOperator.GreaterThan => (all ? high : low) > 0,
                    SqlBinaryOperator.GreaterOrEqual => (all ? high : low) >= 0,
                    SqlBinaryOperator.LessThan => (all ? low : high) < 0,
                    SqlBinaryOperator.LessOrEqual => (all ? low : high) <= 0,
                    _ => throw new SqlExecutionException(SqlExecutionException.InternalErrorCode, ErrorMessages.QuerySourceRequired),
                };
                decisive = matches != all;
            }
        }
        catch (Exception failure) when (IsSpillFailure(failure)) { Refuse(failure); throw; }
        return decisive ? !all : _hasNull ? null : all;
    }

    private SqlMembershipHashIndex Index(Collation collation)
    {
        if (_fixedCollation is not null && _index is not null) { return _index; }
        if (_deferredIndexes?.TryGetValue(collation, out var cached) == true) { return cached; }
        using var reader = OpenReader(out var buffer, out long reserved);
        SqlMembershipHashIndex? index = null;
        try
        {
            long before = _statement.PhysicalBytes;
            index = new SqlMembershipHashIndex(_statement, _metrics, _budget, collation, _token);
            while (reader.TryRead(buffer, out int size, _token)) { index.Add(Decode(buffer, size)); }
            index.Seal();
            _bytes += Math.Max(0, _statement.PhysicalBytes - before);
            _partitions += index.Partitions;
            _passes += index.Passes;
            if (_fixedCollation is not null)
            {
                _index = index;
                reader.Dispose();
                _input!.Dispose();
                _input = null;
            }
            else { (_deferredIndexes ??= []).Add(collation, index); }
            return index;
        }
        catch { index?.Dispose(); throw; }
        finally { _metrics.ReleasePlainSelectMemory(reserved); }
    }

    private (object? Minimum, object? Maximum) Extrema(Collation collation)
    {
        if (_fixedCollation is not null) { return (_minimum, _maximum); }
        if (_deferredExtrema?.TryGetValue(collation, out var cached) == true) { return cached; }
        object? min = null, max = null;
        using var reader = OpenReader(out var buffer, out long reserved);
        try
        {
            while (reader.TryRead(buffer, out int size, _token)) { Reduce(Decode(buffer, size), collation, ref min, ref max); }
            long bytes = SqlHashJoinTable.ValueBytes(min) + SqlHashJoinTable.ValueBytes(max);
            _metrics.ReservePlainSelectMemory(bytes, _budget);
            _reserved += bytes;
            (_deferredExtrema ??= []).Add(collation, (min, max));
            return (min, max);
        }
        finally { _metrics.ReleasePlainSelectMemory(reserved); }
    }

    private static void Reduce(object value, Collation collation, ref object? minimum, ref object? maximum)
    {
        if (minimum is null || SqlValueComparer.Compare(value, minimum, collation) < 0) { minimum = value; }
        if (maximum is null || SqlValueComparer.Compare(value, maximum, collation) > 0) { maximum = value; }
    }

    private StorageTempRunReader OpenReader(out byte[] buffer, out long bytes)
    {
        bytes = StorageTempSpace.PageSize + (long)_maxEncoded + _maxDecoded + 256;
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        try { buffer = new byte[_maxEncoded]; return _input!.OpenReader(StorageTempSpace.PageSize); }
        catch { _metrics.ReleasePlainSelectMemory(bytes); throw; }
    }

    private static object Decode(byte[] buffer, int size)
    {
        if (!SqlTempRowCodec.TryDecode(buffer.AsSpan(0, size), out var row) || row is not [object value])
        { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
        return value;
    }

    private static bool IsSpillFailure(Exception cause) => cause is StorageTempException or AggregateException ||
        cause is SqlExecutionException sql && (sql.Diagnostics[0].Code is SqlExecutionException.StatementMemoryBudgetCode ||
            sql.Diagnostics[0].Code?.StartsWith("CK05", StringComparison.Ordinal) == true);

    private void Refuse(Exception cause)
    {
        if (SqlOperatorSpillRefusal.RowFailure(_metrics, cause) is { } rowFailure) { throw rowFailure; }
        _refusal.Data[nameof(SqlMembershipVector)] = cause;
        ExceptionDispatchInfo.Throw(_refusal);
    }

    internal static void CloseStatement(SqlStatementMetrics metrics)
    {
        if (_active?.TryGetValue(metrics, out var vectors) != true) { return; }
        _active!.Remove(metrics);
        foreach (var vector in vectors!) { vector.Dispose(); }
    }

    public void Dispose()
    {
        if (_disposed) { return; }
        _disposed = true;
        try
        {
            _input?.Dispose();
            _index?.Dispose();
            if (_deferredIndexes is not null) { foreach (var index in _deferredIndexes.Values) { index.Dispose(); } }
        }
        catch (Exception failure) when (IsSpillFailure(failure)) { _refusal.Data["MembershipCleanup"] = failure; }
        finally
        {
            if (_active?.TryGetValue(_metrics, out var vectors) == true) { vectors.Remove(this); }
            _metrics.ReleasePlainSelectMemory(_reserved);
            _lifetime.DetachStatement(_statement);
            SqlIndexedSpillMetrics.Record(_metrics, _query, _bytes, _partitions, _passes);
        }
    }

    private sealed class DebugView { public DebugView(SqlMembershipVector value) { } }
}
