using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // An inner that the first pass of a limited loop did not keep, and one that fits in neither memory nor a file.
    private static readonly List<object?[]> _largeInner = [];
    private static readonly List<object?[]> _unkeptInner = [];

    // Only the final retry uses this plan. A fitting list can otherwise
    // leave no room for the reader of a subsequent non-fitting list.
    private sealed record SpoolJoinInners : SqlJoinPlan
    {
        internal SpoolJoinInners(SqlJoinPlan plan, SqlExecutionException refusal) : base(plan)
        { Refusal = refusal; }

        internal SqlExecutionException Refusal { get; }
    }

    private bool CanSpillNestedLoopRows(SqlJoinPlan plan, SqlDatabaseSession? owner)
        => CanSpillKeptRows(plan, owner) && plan.Steps.Exists(static step => step.Hash is null && step.Access is null);

    // A hash may stand beside a nested loop, also above one in a tree, and beside a step that reads its rows from an index.
    private bool CanSpillMixedJoinBuild(SqlJoinPlan plan, SqlDatabaseSession? owner)
        => CanSpillJoinRows(plan, owner) || !plan.IsDistinct && CanSpillKeptRows(plan, owner);

    private bool CanSpillKeptRows(SqlJoinPlan plan, SqlDatabaseSession? owner)
        => owner?.Database.Engine.TempSpace is not null && CanSpillJoinInput(plan) && CanSpillValues &&
            !HasOperatorSpillCorrelation(plan) && !plan.Bindings.Exists(static binding => binding.Source.Derived is { IsCorrelated: true });

    // A limited loop may finish before the first outer row has used the whole inner. The rows that it
    // reads until then are kept while the statement uses half of its memory at most, because the delivered
    // rows need the rest. The next outer row can only come after this pass, and it reads a larger inner once more.
    private IEnumerable<object?[]> ReadFirstPass(IEnumerable<object?[]> input,
        (List<object?[]>? Rows, SqlSelectMemory Memory)[] buffered, int level, SqlJoinPlan plan, CancellationToken token)
    {
        List<object?[]>? rows = [];
        foreach (var row in input)
        {
            if (rows is not null && !TryRetainNestedLoopInner(rows, row, ref buffered[level].Memory, plan, token)) { rows = null; }
            yield return row;
        }
        buffered[level].Rows = rows ?? _largeInner;
        if (rows is not null) { SqlRowCollector.ObserveBuffer?.Invoke("join-inner", rows); }
    }

    private bool TryRetainNestedLoopInner(List<object?[]> rows, object?[] row, ref SqlSelectMemory memory, SqlJoinPlan plan, CancellationToken token)
    {
        if (_metrics is null || _metrics.HashMemoryBytes <= _definitions.StatementMemoryBudget / 2)
        {
            try { RetainNestedLoopInner(rows, row, ref memory, plan, null, token); return true; }
            catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode) { }
        }
        rows.Clear(); rows.Capacity = 0;
        ReleaseSelectMemory(ref memory);
        return false;
    }

    // A join that has delivered a row cannot start again with a smaller plan. When its inner
    // does not fit then, each outer row reads the inner again.
    private void KeepNestedLoopInner(IEnumerable<object?[]> input, ref (List<object?[]>? Rows, SqlSelectMemory Memory) inner,
        bool isDelivering, SqlJoinPlan plan, SqlDatabaseSession? owner, CancellationToken token)
    {
        var rows = new List<object?[]>();
        inner.Rows = rows;
        try
        {
            foreach (var row in input) { RetainNestedLoopInner(rows, row, ref inner.Memory, plan, owner, token); }
            (inner.Memory.Spool as SqlJoinInnerSpool)?.Seal(token);
            SqlRowCollector.ObserveBuffer?.Invoke("join-inner", rows);
        }
        catch (SqlExecutionException failure) when (isDelivering && failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
        {
            inner.Memory.Spool?.Dispose();
            ReleaseSelectMemory(ref inner.Memory);
            inner.Rows = _unkeptInner;
        }
    }

    private void RetainNestedLoopInner(List<object?[]> rows, object?[] row, ref SqlSelectMemory memory,
        SqlJoinPlan plan, SqlDatabaseSession? owner, CancellationToken token)
    {
        if (memory.Spool is SqlJoinInnerSpool spool) { spool.Append(row, token); return; }
        if (plan is SpoolJoinInners retry && owner is not null)
        {
            SqlJoinInnerSpool.Add(rows, row, ref memory, _metrics!, _definitions.StatementMemoryBudget,
                owner, retry.Refusal, token);
            return;
        }
        try { RetainSelectRow(ref memory, row); rows.Add(row); }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
            && CanSpillNestedLoopRows(plan, owner))
        { SqlJoinInnerSpool.Add(rows, row, ref memory, _metrics!, _definitions.StatementMemoryBudget, owner!, failure, token); }
    }

    private static IEnumerable<object?[]> ReadNestedLoopInner(List<object?[]> rows, in SqlSelectMemory memory, CancellationToken token)
        => memory.Spool is SqlJoinInnerSpool spool ? spool.Read(token) : rows;
}
