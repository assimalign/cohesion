using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // These checks precede function resolution so a PostgreSQL set generator
    // in the target list has its locking diagnostic even without a scalar overload.
    private void CheckSelectLocking(SqlSelectExpression select)
    {
        if (HasWindows(select))
        { throw new SqlPlanningException("CS01086", ErrorMessages.LockRowsWindow, select.Location); }
        if (ProjectsOrOrdersByAggregate(select))
        { throw new SqlPlanningException("CS01085", ErrorMessages.LockRowsAggregate, select.Location); }
        foreach (var column in select.Columns)
        {
            if (column.Expression is null) { continue; }
            foreach (var node in WalkSubqueries(column.Expression))
            {
                if (node is SqlFunctionCallExpression call &&
                    call.FunctionName.ToUpperInvariant() is "GENERATE_SERIES" or "GENERATE_SUBSCRIPTS" or "UNNEST" or
                        "JSON_ARRAY_ELEMENTS" or "JSONB_ARRAY_ELEMENTS" or "JSON_EACH" or "JSONB_EACH" &&
                    !_functions.Catalog.TryGetOverloads(call.FunctionName, out _))
                { throw new SqlPlanningException("CS01087", ErrorMessages.LockRowsSetFunction, call.Location); }
            }
        }
        if (select.From.Count == 0)
        { throw new SqlPlanningException("CS01092", ErrorMessages.LockRowsTarget, select.Location); }
    }

    private static SqlLockRowsPlan PlanLockRows(SqlSelectExpression select, SqlLockingClause clause, SqlRelationPlan input)
    {
        IReadOnlyList<SqlRelationBinding> bindings = input switch
        {
            SqlSelectPlan scan => [new SqlRelationBinding(new SqlRelationSource(scan.Table), select.From[0].Table, 0)],
            SqlJoinPlan join => join.Bindings,
            _ => throw new SqlPlanningException("CS01088", ErrorMessages.LockRowsSystem, select.Location),
        };
        var names = new HashSet<string>(clause.Tables, StringComparer.OrdinalIgnoreCase);
        var targets = new List<(int Binding, SqlCatalogTable Table, string Name)>();
        var nullable = new HashSet<int>();
        if (input is SqlJoinPlan { Tree: { } root })
        {
            // RIGHT was normalized by exchanging children. Always inspect the
            // entire null-extended subtree, including grouped inner joins.
            var pending = new Stack<SqlJoinTree>();
            pending.Push(root);
            while (pending.TryPop(out var node))
            {
                if (node.Step is not { } step) { continue; }
                if (step.Kind is SqlJoinType.LeftOuter or SqlJoinType.RightOuter or SqlJoinType.FullOuter)
                { nullable.UnionWith(node.Right!.Leaves()); }
                if (step.Kind == SqlJoinType.FullOuter) { nullable.UnionWith(node.Left!.Leaves()); }
                pending.Push(node.Left!);
                pending.Push(node.Right!);
            }
        }
        for (int i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            string name = binding.Reference.Alias ?? binding.Source.Name;
            if (clause.Tables.Count != 0 && !names.Contains(name)) { continue; }
            if (binding.Source.View is not null)
            { throw new SqlPlanningException("CS01088", ErrorMessages.LockRowsSystem, select.Location); }
            if (binding.Source.Derived?.CatalogView is not null)
            { throw new SqlPlanningException("CS01089", ErrorMessages.LockRowsView, select.Location); }
            if (binding.Source.Table is not { } table)
            { throw new SqlPlanningException("CS01090", ErrorMessages.LockRowsDerived, select.Location); }
            if (nullable.Contains(i))
            { throw new SqlPlanningException("CS01091", ErrorMessages.LockRowsOuter, select.Location); }
            targets.Add((i, table, name));
        }
        if (names.Count != 0 && (targets.Count != names.Count || !names.SetEquals(targets.Select(t => t.Name))))
        { throw new SqlPlanningException("CS01092", ErrorMessages.LockRowsTarget, select.Location); }
        if (input is SqlJoinPlan joined) { input = new SqlLockJoinPlan(joined, targets); }
        return new SqlLockRowsPlan(input, clause, targets);
    }
}
