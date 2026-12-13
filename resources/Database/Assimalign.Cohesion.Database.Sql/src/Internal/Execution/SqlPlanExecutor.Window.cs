using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Cached plans keep bound expressions. Only this execution's copy holds their values.
    private SqlPlan InitializeWindow(SqlPlan plan, CancellationToken cancellationToken)
    {
        bool needsValues = plan switch
        {
            SqlWindowAggregatePlan p => NeedsValues(p.Limit, p.Offset),
            SqlSelectPlan p => NeedsValues(p.Limit, p.Offset),
            SqlJoinPlan p => NeedsValues(p.Limit, p.Offset),
            SqlGroupPlan p => NeedsValues(p.Limit, p.Offset),
            SqlSystemViewPlan p => NeedsValues(p.Limit, p.Offset),
            SqlConstantPlan p => NeedsValues(p.Limit, p.Offset),
            SqlSetOperationPlan p => NeedsValues(p.Limit, p.Offset),
            _ => false,
        };
        if (!needsValues) { return plan; }
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        return plan switch
        {
            SqlWindowAggregatePlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            SqlSelectPlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            SqlJoinPlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            SqlGroupPlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            SqlSystemViewPlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            SqlConstantPlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            SqlSetOperationPlan p when NeedsValues(p.Limit, p.Offset) => p with { Limit = p.Limit?.Initialize(evaluator), Offset = p.Offset?.Initialize(evaluator) },
            _ => plan,
        };
    }

    private async Task<DatabaseResult> ExecuteCountedAsync(SqlPlan input, SqlStatementContext statement,
        CancellationToken cancellationToken, SqlDatabaseSession? spillOwner = null, Location? location = null)
    {
        await PrepareSubqueryCountsAsync(input, statement, cancellationToken).ConfigureAwait(false);
        return await (spillOwner is null ? ExecuteAsync(input, statement, cancellationToken)
            : ExecuteRootAsync(input, statement, cancellationToken, spillOwner, location)).ConfigureAwait(false);
    }

    // Prepare the selected branches before scanning any input. Row windows everywhere
    // (including DISTINCT ON and recursive pull consumers) then read the checked, cached
    // values through their normal initialization path. nodeLimit.c evaluates OFFSET first.
    private async ValueTask PrepareSubqueryCountsAsync(SqlPlan input, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        var (limit, offset) = RowCounts(input);
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        if (offset?.Expression is { } skip)
        {
            await PrepareValueInOrderAsync(skip, [], statement, cancellationToken).ConfigureAwait(false);
            offset.Validate(EvaluatePrepared(skip, evaluator, []));
        }
        if (limit?.Expression is { } take)
        {
            await PrepareValueInOrderAsync(take, [], statement, cancellationToken).ConfigureAwait(false);
            limit.Validate(EvaluatePrepared(take, evaluator, []));
        }
    }

    private static (SqlRowCount? Limit, SqlRowCount? Offset) RowCounts(SqlPlan plan)
        => plan switch
        {
            SqlLockRowsPlan p => RowCounts(p.Input),
            SqlConstantPlan p => (p.Limit, p.Offset), SqlSelectPlan p => (p.Limit, p.Offset),
            SqlSystemViewPlan p => (p.Limit, p.Offset), SqlJoinPlan p => (p.Limit, p.Offset),
            SqlDistinctOnPlan p => (p.Limit, p.Offset),
            SqlGroupPlan p => (p.Limit, p.Offset), SqlWindowAggregatePlan p => (p.Limit, p.Offset),
            SqlSetOperationPlan p => (p.Limit, p.Offset), _ => (null, null),
        };

    private static bool NeedsValues(SqlRowCount? limit, SqlRowCount? offset)
        => limit?.Expression is not null || offset?.Expression is not null;
}
