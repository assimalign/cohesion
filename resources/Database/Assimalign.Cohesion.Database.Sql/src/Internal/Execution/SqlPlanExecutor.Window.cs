using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Cached plans keep bound expressions. Only this execution's copy holds their values.
    private SqlPlan InitializeWindow(SqlPlan plan, CancellationToken cancellationToken)
    {
        // An OFFSET subquery can need a frame of its own even when the WITH input
        // needs no rows. Enter that frame without filling the enclosing relations.
        plan = SkipEmptyWith(plan);
        var (limit, offset) = RowCounts(plan);
        if (!NeedsValues(limit, offset)) { return plan; }
        if (plan is SqlLockRowsPlan locking)
        {
            var initialized = locking with { Input = (SqlRelationPlan)InitializeWindow(locking.Input, cancellationToken) };
            _metrics?.ShareAnalysis(plan, initialized);
            _metrics?.ShareAnalysis(locking.Input, initialized.Input);
            return initialized;
        }
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        var result = WithCounts(plan, limit?.Initialize(evaluator), offset?.Initialize(evaluator));
        if (plan is SqlDistinctOnPlan) { _metrics?.ShareAnalysis(plan, result); }
        return result;
    }

    private static SqlPlan WithCounts(SqlPlan plan, SqlRowCount? limit, SqlRowCount? offset) => plan switch
    {
        SqlWindowAggregatePlan p => p with { Limit = limit, Offset = offset },
        SqlSelectPlan p => p with { Limit = limit, Offset = offset },
        SqlJoinPlan p => p with { Limit = limit, Offset = offset },
        SqlGroupPlan p => p with { Limit = limit, Offset = offset },
        SqlSystemViewPlan p => p with { Limit = limit, Offset = offset },
        SqlConstantPlan p => p with { Limit = limit, Offset = offset },
        SqlSetOperationPlan p => p with { Limit = limit, Offset = offset },
        SqlDistinctOnPlan p => p with { Limit = limit, Offset = offset },
        _ => plan,
    };

    private static SqlPlan SkipEmptyWith(SqlPlan plan)
    {
        if (plan is SqlWithPlan && RowCounts(StatementInput(plan)).Limit?.KnownCount == 0)
        { while (plan is SqlWithPlan with) { plan = with.Input; } }
        return plan;
    }

    // Wrappers normally leave count expressions for their own execution frame. A known
    // zero needs no frame or relations unless OFFSET itself depends on a subquery.
    private DatabaseResult? EmptyWindow(SqlPlan plan, CancellationToken token)
    {
        if (StatementInput(plan) is not SqlRelationPlan input) { return null; }
        var (limit, offset) = RowCounts(input);
        if (limit?.KnownCount != 0) { return null; }
        if (offset?.Expression is { } expression)
        {
            if (HasRetentionSubquery(expression)) { return null; }
            offset.Initialize(ExecutionEvaluator(_subqueryValues, token));
        }
        return MaterializeProjected(input.OutputProjections, []);
    }

    // Carry a consumer's bound through wrappers, leaving the operand's own OFFSET
    // and any smaller LIMIT in place. Never evaluate a count during planning.
    private static SqlPlan BoundRows(SqlPlan plan, long maximum, bool exists = false)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        var (limit, offset) = RowCounts(StatementInput(plan));
        // Keep the EXISTS cost floor even with an explicit OFFSET or positive LIMIT.
        // Unknown and invalid counts still need their execution-time evaluation.
        bool first = exists && (limit is null || limit.KnownCount > 0);
        if (ReferenceEquals(limit, SqlRowCount.FirstRow) ||
            !first && limit is not null && (limit.Count <= maximum || limit.KnownCount <= maximum)) { return plan; }
        return plan switch
        {
            SqlWithPlan p => p with { Input = BoundRows(p.Input, maximum, exists) },
            SqlSubqueryPlan p => p with { Input = BoundRows(p.Input, maximum, exists) },
            SqlCorrelatedSubqueryPlan p => p with { Input = BoundRows(p.Input, maximum, exists) },
            SqlLockRowsPlan p => p with { Input = (SqlRelationPlan)BoundRows(p.Input, maximum, exists) },
            _ when first => WithCounts(plan, SqlRowCount.FirstRow, offset),
            _ => WithCounts(plan, limit is null ? new(null, "LIMIT", null, maximum) : limit with { Count = maximum }, offset),
        };
    }

    private static SqlPlan BoundSubquery(SqlSubqueryBinding query)
    {
        if (query.Kind is not (SqlSubqueryKind.Scalar or SqlSubqueryKind.Exists) ||
            StatementInput(query.Query) is not (SqlSelectPlan { OrderBy.Count: 0 } or SqlJoinPlan { OrderBy.Count: 0 }
                or SqlSystemViewPlan { OrderBy.Count: 0 } or SqlSetOperationPlan { OrderBy.Count: 0 })) { return query.Query; }
        return query.Kind == SqlSubqueryKind.Exists ? BoundRows(query.Query, 1, exists: true) : BoundRows(query.Query, 2);
    }

    private static long UnionRows(SqlSetOperationPlan plan)
    {
        if (plan is not { Operator: SqlSetOperator.Union, OrderBy.Count: 0, Limit.KnownCount: { } take }
            || plan.Offset is { KnownCount: null }) { return long.MaxValue; }
        return take + Math.Min(plan.Offset?.KnownCount ?? 0, long.MaxValue - take);
    }

    private static SqlPlan BoundUnionOperand(SqlSetOperationPlan plan, SqlPlan operand)
    {
        long rows = UnionRows(plan);
        return plan.IsAll && !plan.ContainsRecursion && rows is > 0 and < long.MaxValue ? BoundRows(operand, rows) : operand;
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
