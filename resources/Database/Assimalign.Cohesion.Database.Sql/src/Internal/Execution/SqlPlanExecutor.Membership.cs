using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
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

    private object?[] AdmitSubqueryValues(SqlSubqueryValues frame, SqlSubqueryBinding query, object?[] values,
        SqlStatementContext statement, CancellationToken token)
    {
        if (SqlMembershipVector.For(values) is not null) { return values; }
        try
        {
            if (frame.Window is { } owner) { owner.RetainSubquery(query, values); }
            else { frame.Admit(values, query.IsCorrelated, query.IsRowCount); }
        }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure) && CanSpillMembership(query, statement))
        { return SpillCachedVector(query, values, statement, failure, token); }

        if (query.Kind != SqlSubqueryKind.Set || query.IsCorrelated || values.Length <= SqlMembershipSet.LinearLimit ||
            query.UseSite.Comparison is not { } comparison) { return values; }
        var quantified = comparison as SqlBoundQuantifiedComparison;
        var bound = quantified?.Collation ?? ((SqlBoundInSubquery)comparison).Collation;
        if (!bound.IsFixed || !SqlMembershipSet.Compatible(values, token)) { return values; }
        int capacity = SqlMembershipSet.Capacity(values.Length, quantified?.Operator ?? SqlBinaryOperator.Equal,
            quantified?.All == true);
        if (capacity < 0) { return values; }

        // Only the vector shares payload with a window. Its lookup has no aliases. It takes the
        // allowance beside the budget, or one plain reservation that lasts across the handoff.
        long bytes = SqlMembershipSet.Bytes(capacity);
        var metrics = statement.Metrics;
        bool optional = !metrics.FitsLookupAllowance(bytes, _definitions.StatementMemoryBudget);
        try { if (optional) { metrics.ReservePlainSelectMemory(bytes, _definitions.StatementMemoryBudget); } }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
        {
            if (!CanSpillMembership(query, statement)) { return values; }
            return TryIndexAdmittedValues(frame, query, values, statement, failure, token);
        }
        try
        {
            var set = SqlMembershipSet.Create(values, bound.Resolve(null), capacity, optional, token);
            frame.StatementValues.RegisterMembership(values, set, metrics);
            return values;
        }
        catch { if (optional) { metrics.ReleasePlainSelectMemory(bytes); } throw; }
    }

    private object?[] TryIndexAdmittedValues(SqlSubqueryValues frame, SqlSubqueryBinding query, object?[] values,
        SqlStatementContext statement, SqlExecutionException refusal, CancellationToken token)
    {
        // Keep the admitted input intact until the file and its directory are
        // both ready. A quota or workspace refusal must leave a usable list.
        var state = statement.Metrics.BeginSpill();
        var first = state.FirstRefusal;
        var last = state.LastRefusal;
        SqlMembershipVector? vector = null;
        try
        {
            vector = new SqlMembershipVector(query, statement, _definitions.StatementMemoryBudget, refusal, token);
            foreach (var item in values) { vector.Append(item); }
            var handle = vector.Finish();
            vector.PrepareIndex();
            if (frame.Window is { } window)
            {
                window.DeferredValues!.Remove(query);
                window.ReleaseRow(values);
                window.Release(32);
            }
            else if (RecursiveState is { } recursive) { recursive.Memory.ReleaseRow(values); }
            else { frame.ReleaseIndependent(SqlSelectMemory.VectorBytes(values)); }
            vector = null;
            return handle;
        }
        catch (Exception failure) when (failure is StorageTempException || failure is SqlExecutionException sql &&
            (SqlWindowInputSpool.IsMemoryRefusal(sql) || SqlOperatorSpillRefusal.IsTemporary(statement.Metrics, sql)))
        { return values; }
        finally
        {
            vector?.Dispose();
            state.FirstRefusal = first;
            state.LastRefusal = last;
        }
    }

    // Independent values can share a wide parameter in the ledger. Once the
    // stage is done each statement slot needs its own reservation or index.
    private void TransferWindowValues(SqlWindowMemory.Stage memory, SqlStatementContext statement, CancellationToken token)
    {
        if (memory.DeferredValues is not { } queries) { return; }
        var frame = _subqueryValues!;
        long bytes = 0;
        foreach (var query in queries) { bytes += SqlSelectMemory.VectorBytes(frame.StatementValues[query.Slot]); }
        memory.Dispose();
        try { frame.AdmitIndependent(bytes); }
        catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
        {
            foreach (var query in queries)
            {
                if (!CanSpillMembership(query, statement)) { continue; }
                var values = frame.StatementValues[query.Slot];
                frame.StatementValues.ReleaseMembership(values);
                bytes -= SqlSelectMemory.VectorBytes(values);
                var handle = SpillCachedVector(query, values, statement, failure, token);
                frame.StatementValues[query.Slot] = handle;
                frame.Set(query.Slot, handle);
                try { frame.AdmitIndependent(bytes); return; }
                catch (SqlExecutionException next) when (SqlWindowInputSpool.IsMemoryRefusal(next))
                { failure.Data[nameof(SqlSubqueryValues)] = next; }
            }
            throw;
        }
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
        SqlStatementContext statement, CancellationToken token, SqlWindowMemory? destination)
    {
        if (rows is [SqlMembershipVector vector]) { vector.Append(value); vector.ClearConsumed(result); return; }
        // A reference already held by the receiving window needs only a list
        // slot. The child's own result stays charged until the copy completes.
        try
        {
            if (destination?.OwnsPayload(value) == true) { ReserveSelectMemory(ref retained, 8); }
            else { RetainSelectValue(ref retained, value, 8); }
            rows.Add(value);
        }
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
        ref SqlSelectMemory copy, SqlSubqueryBinding query, SqlStatementContext statement, CancellationToken token,
        SqlWindowMemory? destination)
    {
        try
        {
            if (arrayBytes != 0) { ReserveSelectMemory(ref copy, arrayBytes); }
            else if (destination?.OwnsPayload(value) != true) { RetainSelectValue(ref copy, value); }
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
