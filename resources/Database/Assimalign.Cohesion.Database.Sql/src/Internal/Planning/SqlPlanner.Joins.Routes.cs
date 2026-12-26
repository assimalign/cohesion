using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    /// <summary>
    /// Adds the ways to the table that a join starts at from the other tables that an index restricts, over the equalities that
    /// join them.
    /// </summary>
    /// <param name="plan">The join, with its tables in the written order.</param>
    /// <param name="filters">What every row of a table satisfies when a result contains it.</param>
    /// <param name="bounds">The comparisons with constants among the filters, by column.</param>
    /// <param name="optional">The tables that a result can be without.</param>
    private SqlJoinPlan AddRoutes(SqlJoinPlan plan, List<SqlBoundExpression>[] filters,
        Dictionary<int, List<(SqlBinaryOperator Op, object? Value)>>[] bounds, bool[] optional)
    {
        if (bounds.TrueForAll(bound => bound.Count == 0)) { return plan; }
        var first = plan.Steps[0];
        // An INNER JOIN starts at its second table when that one refers to the first. Any other join starts as it is written.
        int target = HasUniqueKey(0) ? 1 : 0;
        if (target == 0 && first.Access is { InnerBinding: 0 })
        {
            first = first with { Access = SelectJoinAccessPath(plan.Bindings, plan.Columns, ColumnEqualities(first.Condition), 1, maySwap: false, firstBinding: 0) };
        }
        // When both tables of the first INNER JOIN can have many rows for one of the other, costing chooses between them. A way
        // would find the few rows of the restricted one, and the join would then read all that go with the target.
        int other = 1 - target;
        if (first.Kind != SqlJoinType.LeftOuter && filters[other].Count != 0 && !HasUniqueKey(other)) { return plan; }
        List<SqlJoinRoute>? routes = null;
        for (int i = 0; i < plan.Bindings.Count; i++)
        {
            if (i == target || optional[i] || bounds[i].Count == 0 || plan.Bindings[i].Source.Table is not { } table ||
                SelectAccessPath(table, bounds[i]) is not SqlIndexSeekPath start) { continue; }
            var steps = new List<(SqlBoundExpression? Filter, SqlJoinIndexPath Seek)>();
            int binding = i;
            while (binding != target && Back(binding) is { } seek)
            {
                steps.Add((Conjunction(filters[binding]), seek));
                binding = seek.InnerBinding;
            }
            if (binding == target) { (routes ??= []).Add(new(i, start, steps)); }
        }
        return routes is null ? plan : new SqlRoutedJoinPlan(plan, routes, target, first);

        SqlJoinStep Step(int binding) => binding <= 1 ? first : plan.Steps[binding - 1];

        // Whether the join finds the row of this table by a unique key, as an order finds its customer.
        bool HasUniqueKey(int binding) => Step(binding).Access is { Index.IsUnique: true } access && access.InnerBinding == binding &&
            access.OuterOrdinals.Count == access.Index.ColumnNames.Count;

        // From a row of this table to the rows before it that it joins with. An equality rejects a NULL, so a result with a row
        // of this table also has a row there.
        SqlJoinIndexPath? Back(int binding)
        {
            var equalities = ColumnEqualities(Step(binding).Condition);
            SqlJoinIndexPath? seek = null;
            for (int i = 0; seek is null && i < (binding == 0 ? 2 : binding); i++)
            {
                seek = i == binding ? null : SelectJoinAccessPath(plan.Bindings, plan.Columns, equalities, i, maySwap: false, source: plan.Bindings[binding]);
            }
            return seek;
        }
    }
}
