using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private (SqlCatalogTable Table, SqlExpressionEvaluator Evaluator, SqlDmlSource? Source,
        IReadOnlyList<SqlSubqueryBinding> Queries) BindDmlSources(SqlTableReference target,
        IReadOnlyList<SqlFromItem> sources, SqlExpression? where, SqlQueryExpression statement,
        bool merge = false, bool sourceFirst = false, bool forceTree = false)
    {
        if (sources.Count == 0)
        {
            var children = BindDmlSubqueries(where, target);
            var table = ResolveTable(target);
            return (table, DmlEvaluator(table.Columns, null, target), null, children);
        }

        var targetTable = ResolveTable(target);
        var first = new SqlRelationSource(targetTable);
        // Cache derived-source bindings across namespace construction and expression binding.
        _queryScopes ??= new();
        // A prefix of the bindings describes a flat ON, but misses joins inside groups and
        // cannot recover an earlier namespace after a later USING has merged its columns.
        var joinScopes = merge || sources.Exists(NeedsJoinTree)
            ? new Dictionary<SqlExpression, SqlExpressionEvaluator>() : null;
        var bindings = BindJoinSources(sources, statement, first, out var columns, out _, out _, out _,
            metadataOnly: true, target: target, forceTree: forceTree, sourceFirst: sourceFirst, dmlScopes: joinScopes);
        var evaluator = DmlEvaluator(columns, bindings, target, foldConstants: !merge);
        int scopeId = NextCorrelationScope();
        var queries = new List<SqlSubqueryBinding>();
        if (joinScopes is not null)
        {
            // Parenthesized source joins retain each ON namespace, including nested groups.
            // The target and sibling comma items remain absent from those namespaces.
            foreach (var join in SourceJoins(sources))
            {
                if (join.Condition is { } on)
                {
                    queries.AddRange(BindSubqueries(WalkSubqueries(on), dml: target,
                        scope: new SqlCorrelationScope(scopeId, joinScopes[on], OuterScope)));
                }
            }
        }
        else
        {
            int start = 1;
            foreach (var item in sources)
            {
                int end = start + 1;
                foreach (var join in item.Joins)
                {
                    end++;
                    if (join.Condition is not null)
                    {
                        // An ON namespace contains only this comma item; the target is separate.
                        var local = evaluator.ForRelations(BindingRange(bindings, start, end - start));
                        queries.AddRange(BindSubqueries(WalkSubqueries(join.Condition), dml: target,
                            scope: new SqlCorrelationScope(scopeId, local, OuterScope)));
                    }
                }
                start = end;
            }
        }
        if (where is not null)
        {
            queries.AddRange(BindSubqueries(WalkSubqueries(where), dml: target,
                scope: new SqlCorrelationScope(scopeId, evaluator, OuterScope)));
        }
        bindings = BindJoinSources(sources, statement, first, out columns, out var steps, out var visibleOrdinals, out var tree, target: target, forceTree: forceTree, sourceFirst: sourceFirst);
        evaluator = DmlEvaluator(columns, bindings, target, foldConstants: !merge);
        // The executor consumes the frame directly. Only SQL columns have projections.
        var projections = new List<SqlProjection>();
        foreach (var binding in bindings)
        {
            for (int i = 0; i < binding.Source.Columns.Count; i++)
            {
                int ordinal = binding.Offset + i;
                projections.Add(PassThrough(columns[ordinal].Name, ordinal, columns, evaluator, keepsLargeValue: true));
            }
        }
        var associations = new SqlJoinPlan(bindings, columns, steps, projections, null, [], null, null, false) { Tree = tree };
        return (targetTable, evaluator, new SqlDmlSource(associations, sourceFirst ? bindings.Count - 1 : 0, visibleOrdinals), queries);
    }

    private SqlExpressionEvaluator DmlEvaluator(IReadOnlyList<SqlCatalogColumn> columns,
        IReadOnlyList<SqlRelationBinding>? bindings, SqlTableReference target, bool foldConstants = true)
        => new(columns, _parameters, bindings, defaultCollation: _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken,
            outerScope: OuterScope, outerDependencies: OuterDependencies, relation: target, foldConstants: foldConstants);
}
