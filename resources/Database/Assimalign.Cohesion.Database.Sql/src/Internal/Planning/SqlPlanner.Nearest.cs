using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Decides what the statement text decides. Costing checks the origin, the counts and the index.
    private SqlSelectPlan WithNearest(SqlSelectPlan plan, SqlSelectExpression select, SqlExpressionEvaluator evaluator)
    {
        bool found = false;
        for (int i = 0; i < plan.OrderBy.Count && !found; i++)
        { found = SqlNearestSelectPlan.IsDistance(SqlNearestSelectPlan.Key(plan, i), out _, out _); }
        if (!found) { return plan; }

        string? reason = plan.OrderBy.Count > 1 ? "ORDER BY has a second key"
            : plan.OrderBy[0].IsDescending ? "descending order"
            : plan.Limit is null ? "no LIMIT"
            : plan.IsDistinct || select.DistinctOn.Count != 0 ? "DISTINCT"
            : select.Locking is not null ? "row locks"
            : _subquerySlots.Count != 0 || HasOuterAccessScope || _queryScopes?.DeferQueryEvaluation == true ||
                ViewDefinitionBinding is not null || _inferringTableOutput && !_tableAsWithData || _commonTableState?.BindingUnused == true
                ? "a subquery or an outer reference"
            // The sort evaluates WHERE for each row and the outputs for each match.
            : select.Where is not null && RequiresRuntimeEvaluation(select.Where, evaluator) || AnyRequiresRuntimeEvaluation(select.Columns, evaluator)
                ? "a volatile expression" : null;
        return new SqlNearestSelectPlan(plan, reason);
    }
}
