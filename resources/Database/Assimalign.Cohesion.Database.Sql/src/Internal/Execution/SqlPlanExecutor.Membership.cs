using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private bool CanSpillMembership(SqlSubqueryBinding query, SqlStatementContext statement)
        => CanPipelineSource && query.Kind == SqlSubqueryKind.Set && query.UseSite.Comparison is not null &&
            ValueSpillMode == SqlValueSpillMode.ValueRunsAndIndexedPartitions && !_definitions.ForceSelectRetentionBasePath &&
            statement.ExecutionSession?.Database.Engine.TempSpace is not null;

    private Task<DatabaseResult> ExecuteMembershipChildAsync(SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken token)
    {
        if (!CanSpillMembership(query, statement)) { return ExecuteAsync(query.Query, statement, token); }
        SqlJsonPathExecution.SetAside(statement.Metrics, statement.ExecutionSession!);
        var child = statement.ForMembershipChild(nestedSpill: query.Query is not (SqlSelectPlan or SqlConstantPlan or SqlSystemViewPlan));
        return statement.Metrics.IsAnalyzing ? ExecuteAnalyzedMembershipBodyAsync(query, child, token) : ExecuteMembershipBodyAsync(query, child, token);
    }

    private async Task<DatabaseResult> ExecuteAnalyzedMembershipBodyAsync(SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken token)
    {
        var metrics = statement.Metrics;
        var parent = SqlSortSpillMetrics.Take(metrics);
        long before = SqlHashSpillMetrics.For(metrics)?.JoinStatement?.PhysicalBytes ?? 0;
        try { return await ExecuteMembershipBodyAsync(query, statement, token).ConfigureAwait(false); }
        finally
        {
            if (SqlSortSpillMetrics.Take(metrics) is { } child)
            { SqlIndexedSpillMetrics.Record(metrics, query, Math.Max(0, child.PhysicalBytes - before), 0, Math.Max(1, child.MergePasses)); }
            SqlSortSpillMetrics.Restore(metrics, parent);
        }
    }

    private Task<DatabaseResult> ExecuteMembershipBodyAsync(SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken token)
    {
        try
        {
            var previous = SqlOperatorSpillRefusal.Latest(statement.Metrics);
            var task = ExecuteAsync(query.Query, statement, token);
            if (!task.IsCompletedSuccessfully) { return AwaitChildAsync(task, statement.Metrics, previous); }
            SqlMembershipVector.ObserveInput(task.Result, statement.Metrics, previous);
            return task;
        }
        catch (Exception failure) when (MembershipChildRefusal(statement.Metrics, failure) is { } refusal) { throw refusal; }

        static async Task<DatabaseResult> AwaitChildAsync(Task<DatabaseResult> task, SqlStatementMetrics metrics, SqlExecutionException? previous)
        {
            try
            {
                var result = await task.ConfigureAwait(false);
                SqlMembershipVector.ObserveInput(result, metrics, previous);
                return result;
            }
            catch (Exception failure) when (MembershipChildRefusal(metrics, failure) is { } refusal) { throw refusal; }
        }
    }

    private static SqlExecutionException? MembershipChildRefusal(SqlStatementMetrics metrics, Exception cause)
    {
        if (SqlOperatorSpillRefusal.RowFailure(metrics, cause) is { } rowFailure) { return rowFailure; }
        var refusal = SqlOperatorSpillRefusal.For(metrics);
        if (refusal is null || ReferenceEquals(refusal, cause) || !(cause is StorageTempException ||
            cause is SqlExecutionException sql && (SqlWindowInputSpool.IsMemoryRefusal(sql) || SqlOperatorSpillRefusal.IsTemporary(metrics, sql))))
        { return null; }
        refusal.Data[nameof(SqlMembershipVector)] = cause;
        return refusal;
    }

    // Called at the existing window-to-statement transfer, after the window has
    // released its grant. Window identity accounting can share one parameter
    // across many slots; the independent statement vectors each charge its value.
    private void AdmitWindowSubqueryMemory(long previousPending, SqlStatementContext statement, CancellationToken token)
    {
        var frame = _subqueryValues;
        if (frame is null) { return; }
        try { frame.AdmitPendingStatementMemory(previousPending); return; }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
        {
            for (var scope = frame; scope is not null; scope = scope.Parent)
            {
                foreach (var entry in scope.Queries)
                {
                    var query = entry.Value;
                    if (query.IsCorrelated || !CanSpillMembership(query, statement) ||
                        !frame.StatementValues.TryGetValue(query.Slot, out var values) ||
                        values.Length == 0 || SqlMembershipVector.For(values) is not null) { continue; }
                    long bytes = SqlSelectMemory.VectorBytes(values);
                    if (!frame.ReleaseCachedVector(bytes, previousPending)) { continue; }
                    var handle = SpillCachedVector(query, values, statement, failure, token);
                    frame.StatementValues[query.Slot] = handle;
                    for (var reader = frame; reader is not null; reader = reader.Parent)
                    {
                        if (reader.TryGet(query.Slot, out var prior) && ReferenceEquals(prior, values)) { reader.Set(query.Slot, handle); }
                    }
                    try { frame.AdmitPendingStatementMemory(previousPending); return; }
                    catch (SqlExecutionException next) when (SqlWindowInputSpool.IsMemoryRefusal(next))
                    { failure.Data[nameof(SqlSubqueryValues)] = next; }
                }
            }
            throw;
        }
    }

    private object?[] AdmitSubqueryValues(SqlSubqueryValues frame, SqlSubqueryBinding query, object?[] values,
        SqlStatementContext statement, CancellationToken token)
    {
        if (SqlMembershipVector.For(values) is not null) { return values; }
        try { frame.Admit(values, query.IsCorrelated, query.IsRowCount); return values; }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
        { return SpillCachedVector(query, values, statement, failure, token); }
    }

    private object?[] SpillCachedVector(SqlSubqueryBinding query, object?[] values, SqlStatementContext statement,
        SqlExecutionException failure, CancellationToken token)
    {
        foreach (var value in values) { SqlMembershipVector.Validate(value, _definitions.StatementMemoryBudget, failure, token); }
        var vector = new SqlMembershipVector(query, statement, _definitions.StatementMemoryBudget, failure, token);
        try
        {
            for (int index = 0; index < values.Length; index++) { vector.Append(values[index]); values[index] = null; }
            return vector.Finish();
        }
        catch { vector.Dispose(); throw; }
    }

    private void AppendMembership(DatabaseResultSet result, List<object?> rows, object? value, ref SqlSelectMemory retained, SqlSubqueryBinding query,
        SqlStatementContext statement, CancellationToken token)
    {
        if (rows is [SqlMembershipVector vector]) { vector.Append(value); vector.ClearConsumed(result); return; }
        try { RetainSelectValue(ref retained, value, 8); rows.Add(value); }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
        {
            ValidateMembershipInput(result, failure, token);
            SqlMembershipVector.Validate(value, _definitions.StatementMemoryBudget, failure, token);
            var spill = DrainMembership(rows, query, statement, failure, token);
            ReleaseSelectMemory(ref retained);
            spill.Append(value);
            spill.ClearConsumed(result);
        }
    }

    private SqlMembershipVector DrainMembership(List<object?> rows, SqlSubqueryBinding query, SqlStatementContext statement,
        SqlExecutionException failure, CancellationToken token)
    {
        foreach (var value in rows) { SqlMembershipVector.Validate(value, _definitions.StatementMemoryBudget, failure, token); }
        var vector = new SqlMembershipVector(query, statement, _definitions.StatementMemoryBudget, failure, token);
        try
        {
            for (int i = 0; i < rows.Count; i++) { vector.Append(rows[i]); rows[i] = null; }
            rows.Clear();
            rows.Capacity = 1;
            rows.Add(vector);
            return vector;
        }
        catch { vector.Dispose(); throw; }
    }

    private void ValidateMembershipInput(DatabaseResultSet result, SqlExecutionException failure, CancellationToken token)
    {
        if (result is not SqlMaterializedResultSet source) { return; }
        foreach (var row in source.Rows)
        { SqlMembershipVector.Validate(row[0], _definitions.StatementMemoryBudget, failure, token); }
    }

    private long AdmitMembershipInput(DatabaseResultSet result, List<object?> rows, SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken token)
    {
        // The archive retained the complete child and its vector together. Once
        // the child has crossed that refusal, dropping its rows from the ledger
        // must not turn the vector into a linear probe for every outer row.
        if (SqlMembershipVector.InputRefusal(result) is { } childRefusal)
        { DrainMembership(rows, query, statement, childRefusal, token); return 0; }
        try { return AdmitSelectResult(result, token); }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
        { ValidateMembershipInput(result, failure, token); DrainMembership(rows, query, statement, failure, token); return 0; }
    }

    private bool AdmitMembershipCopy(List<object?> rows, object? value, long arrayBytes, ref SqlSelectMemory retained,
        ref SqlSelectMemory copy, SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken token)
    {
        try
        {
            if (arrayBytes != 0) { ReserveSelectMemory(ref copy, arrayBytes); }
            else { RetainSelectValue(ref copy, value); }
            return true;
        }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
        {
            DrainMembership(rows, query, statement, failure, token);
            ReleaseSelectMemory(ref retained);
            ReleaseSelectMemory(ref copy);
            return false;
        }
    }

    private static object?[] FinishMembership(List<object?> rows)
    {
        if (rows is not [SqlMembershipVector vector]) { return rows.ToArray(); }
        var handle = vector.Finish();
        rows.Clear();
        return handle;
    }

    private static void DiscardMembership(List<object?> rows)
    {
        if (rows is [SqlMembershipVector vector]) { vector.Dispose(); }
    }
}
