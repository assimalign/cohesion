using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Once the frame is filled, the inputs already carry the sets for every
    // required table. Only safe table filters can run while following a route.
    internal SqlJoinPlan DeferredRoutes(SqlJoinPlan plan, bool[] optional)
    {
        if (plan.Steps.Count == 0 || plan.Inputs[plan.FirstBinding].Access is
            SqlIndexSeekPath { IsUniqueEquality: true } or SqlOuterSeekPath or SqlKeyedRowsPath) { return plan; }
        var filters = plan.Inputs.MapToArray(static input => input.Filter is { } predicate
            ? new List<SqlBoundExpression> { predicate } : []);
        // A required LEFT partner can have a safe WHERE restriction which
        // belongs to its route and cannot be pushed into its input filter.
        if (plan is SqlRoutedJoinPlan routed)
        {
            foreach (var route in routed.Routes)
            {
                int binding = route.Binding;
                foreach (var (filter, step) in route.Steps)
                {
                    if (filter is not null) { filters[binding] = [filter]; }
                    binding = step.InnerBinding;
                }
            }
        }
        return AddRoutes(plan, filters, optional, useInputs: true);
    }

    /// <summary>
    /// Adds the ways to the table that a join starts at from the other tables that an index restricts, over the equalities that
    /// join them.
    /// </summary>
    /// <param name="plan">The join, with its tables in the written order.</param>
    /// <param name="filters">What every row of a table satisfies when a result contains it.</param>
    /// <param name="optional">The tables that a result can be without.</param>
    /// <param name="useInputs">Whether the inputs include the restrictions of the filled frame.</param>
    private SqlJoinPlan AddRoutes(SqlJoinPlan plan, List<SqlBoundExpression>[] filters,
        bool[] optional, bool useInputs = false)
    {
        if (filters.TrueForAll(filter => filter.Count == 0) &&
            (!useInputs || !plan.Inputs.Exists(static input => input.Access is SqlIndexSeekPath))) { return plan; }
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
        bool restrictedPair = first.Kind != SqlJoinType.LeftOuter && !HasUniqueKey(other) &&
            (filters[other].Count != 0 || plan.Inputs[other].Access is SqlIndexSeekPath);
        if (restrictedPair)
        {
            // A later seek can reach the restricted member of a many-to-many
            // pair without first following all of its matches to the other one.
            if (plan.Bindings.Count == 2 || filters[target].Count != 0) { return plan; }
            target = other;
            first = first with { Access = SelectJoinAccessPath(plan.Bindings, plan.Columns,
                ColumnEqualities(first.Condition), 1, maySwap: false, firstBinding: target) };
        }
        List<SqlJoinRoute>? routes = null;
        for (int i = 0; i < plan.Bindings.Count; i++)
        {
            if (i == target || optional[i] || restrictedPair && i < 2 || plan.Bindings[i].Source.Table is not { } table) { continue; }
            var access = useInputs ? plan.Inputs[i].Access :
                SelectAccessPath(table, Conjunction(filters[i]), plan.Bindings[i].Offset, restrictions: []);
            if (access is not SqlIndexSeekPath start) { continue; }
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
