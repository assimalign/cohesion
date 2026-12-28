using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private bool CanSpillNestedLoopRows(SqlJoinPlan plan, SqlDatabaseSession? owner)
        => CanSpillKeptRows(plan, owner) && plan.Steps.Exists(static step => step.Hash is null && step.Access is null);

    // A hash may stand beside a nested loop, also above one in a tree, and beside a step that reads its rows from an index.
    private bool CanSpillMixedJoinBuild(SqlJoinPlan plan, SqlDatabaseSession? owner)
        => CanSpillJoinRows(plan, owner) || !plan.IsDistinct && CanSpillKeptRows(plan, owner);

    private bool CanSpillKeptRows(SqlJoinPlan plan, SqlDatabaseSession? owner)
        => owner?.Database.Engine.TempSpace is not null && CanPipelineSelectRetention() && CanSpillValues &&
            !HasOperatorSpillCorrelation(plan) && !plan.Bindings.Exists(static binding => binding.Source.Derived is { IsCorrelated: true });

    private void RetainNestedLoopInner(List<object?[]> rows, object?[] row, ref SqlSelectMemory memory,
        SqlJoinPlan plan, SqlDatabaseSession? owner, CancellationToken token)
    {
        if (memory.Spool is SqlJoinInnerSpool spool) { spool.Append(row, token); return; }
        try { RetainSelectRow(ref memory, row, includeWindow: true); rows.Add(row); }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode
            && CanSpillNestedLoopRows(plan, owner))
        { SqlJoinInnerSpool.Add(rows, row, ref memory, _metrics!, _definitions.StatementMemoryBudget, owner!, failure, token); }
    }

    private static IEnumerable<object?[]> ReadNestedLoopInner(List<object?[]> rows, in SqlSelectMemory memory, CancellationToken token)
        => memory.Spool is SqlJoinInnerSpool spool ? spool.Read(token) : rows;
}
