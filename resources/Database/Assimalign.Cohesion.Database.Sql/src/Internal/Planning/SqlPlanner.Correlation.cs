using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private static SqlPlan WrapSubqueries(SqlPlan input, IReadOnlyList<SqlSubqueryBinding> queries)
        => queries.Count == 0 ? input : queries.Exists(query => query.IsCorrelated)
            ? new SqlCorrelatedSubqueryPlan(input, queries) : new SqlSubqueryPlan(input, queries);

    private SqlCorrelationScope CreateCorrelationScope(SqlSelectExpression? select, SqlTableReference? dml)
    {
        _queryScopes ??= new();
        IReadOnlyList<SqlCatalogColumn> columns;
        IReadOnlyList<SqlRelationBinding>? bindings = null;
        SqlReadColumns? reads = null;
        SqlRelationReference? reference;
        if (select is not null && select.From.Count > 0)
        {
            reference = select.From[0].Table;
            var source = ResolveRelation(reference, select);
            columns = source.Columns;
            reads = source.Reads;
            if (select.From.Count > 1 || select.From[0].Joins.Count > 0 || source.Derived is not null || select.From[0].Table is SqlJoinedTableReference)
            {
                bindings = BindJoin(select, source, out columns, out _, out _, out _, metadataOnly: true);
            }
        }
        else if (dml is null)
        {
            reference = null;
            columns = [];
        }
        else
        {
            reference = dml;
            columns = ResolveTable(dml).Columns;
        }
        var local = new SqlExpressionEvaluator(columns, _parameters, bindings, defaultCollation: _catalog.DefaultCollation,
            subquerySlots: _subquerySlots, functions: _functions, cancellationToken: _cancellationToken, foldConstants: FoldQueryConstants, relation: reference, reads: reads);
        return new SqlCorrelationScope(NextCorrelationScope(), local, OuterScope) { Bindings = bindings };
    }

    private SqlCorrelationScope SubqueryScope(SqlCorrelationScope scope, SqlSelectExpression? select, SqlExpression source)
    {
        if (select is null) { return scope; }
        if (_queryScopes is { } state)
        {
            foreach (var join in SourceJoins(select.From))
            {
                if (join.Condition is { } condition && ContainsNode(condition, source) &&
                    state.JoinScopes.TryGetValue((select, condition), out var local))
                {
                    return new SqlCorrelationScope(scope.Id, local, scope.Parent);
                }
            }
        }
        bool grouped = select.GroupBy.Count > 0 || select.Having is not null || ProjectsOrOrdersByAggregate(select);
        // Mark the owning level, so a nested call can still belong to an intervening SELECT.
        bool windowFilter = IsWindowFilterSource(select, source);
        if (!grouped)
        {
            return windowFilter ? new SqlCorrelationScope(scope.Id, scope.Local, scope.Parent)
                { Bindings = scope.Bindings, IsWindowFilter = true } : scope;
        }
        if (select.Where is not null && ContainsNode(select.Where, source) ||
            select.GroupBy.Exists(key => ContainsNode(key, source))) { return scope; }
        // Aggregate operands run over source rows, before the grouped output frame exists.
        if (select.Columns.Exists(column => UnderAggregate(column.Expression, source, false)) ||
            select.Having is not null && UnderAggregate(select.Having, source, false) ||
            select.OrderBy.Exists(order => UnderAggregate(order.Expression, source, false)) ||
            select.DistinctOn.Count > 0 && select.DistinctOn.Exists(key => UnderAggregate(key, source, false))) { return scope; }
        // A repeated complete group key reads its retained value, so its children bind over
        // source rows just as the original key does. A matching subquery alone is insufficient.
        foreach (var root in SubqueryRoots(select))
        {
            if (WithinRepeatedGroupKey(root)) { return scope; }
        }
        var groupingKeys = select.GroupBy.Exists(key => key is SqlGroupingSetExpression)
            ? DistinctGroupKeys(select.GroupBy, scope.Local) : select.GroupBy;
        List<SqlBoundGrouping>? groupingCalls = null;
        if (_queryScopes!.HasGroupingCalls)
        {
            var calls = (_queryScopes.GroupingCalls ??= new());
            if (!calls.TryGetValue(select, out groupingCalls)) { calls.Add(select, groupingCalls = []); }
        }
        return new SqlCorrelationScope(scope.Id, scope.Local, scope.Parent, groupingKeys, groupingCalls)
        { Bindings = scope.Bindings, IsWindowFilter = windowFilter };

        bool WithinRepeatedGroupKey(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (!ContainsNode(expression, source)) { return false; }
            foreach (var key in GroupingKeys(select.GroupBy))
            {
                try
                {
                    if (SameGroupExpression(expression, key, scope.Local)) { return true; }
                }
                catch (SqlEvaluationException)
                {
                    // ORDER BY output aliases have no source binding. Its ordinary binder
                    // resolves them later; an unproven match must keep the grouped scope.
                }
            }
            return AnyChild(expression, WithinRepeatedGroupKey);
        }
    }

    private bool IsWindowFilterSource(SqlSelectExpression select, SqlExpression source)
    {
        if (!HasWindows(select)) { return false; }
        foreach (var window in WindowExpressions(select))
        {
            if (window.Function.Filter is { } filter && IsAggregate(window.Function) && ContainsNode(filter, source))
            { return true; }
        }
        return false;
    }

    private bool UnderAggregate(SqlExpression expression, SqlExpression source, bool aggregate)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (ReferenceEquals(expression, source)) { return aggregate; }
        aggregate |= expression is SqlFunctionCallExpression call && IsAggregate(call);
        foreach (var child in Children(expression))
        {
            if (UnderAggregate(child, source, aggregate)) { return true; }
        }
        return false;
    }

    private static bool ContainsNode(SqlExpression expression, SqlExpression source)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return ReferenceEquals(expression, source) || AnyChild(expression, child => ContainsNode(child, source));
    }
}
