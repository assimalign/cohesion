using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Expression and subquery depths on a path through bound SQL function bodies.</summary>
[DebuggerDisplay("{_expressions} expression levels, {_subqueries} subquery levels")]
[DebuggerTypeProxy(typeof(DebugView))]
internal readonly struct SqlFunctionNesting
{
    private readonly int _expressions;
    private readonly int _subqueries;

    private SqlFunctionNesting(int expressions, int subqueries)
    {
        _expressions = expressions;
        _subqueries = subqueries;
    }

    internal SqlFunctionNesting Max(SqlFunctionNesting other)
        => new(Math.Max(_expressions, other._expressions), Math.Max(_subqueries, other._subqueries));

    internal SqlFunctionNesting Descend(int levels = 1) => new(_expressions + levels, _subqueries);
    internal SqlFunctionNesting Subquery() => new(_expressions + 1, _subqueries + 1);
    private SqlFunctionNesting Combine(SqlFunctionNesting body) => new(_expressions + body._expressions, _subqueries + body._subqueries);

    internal SqlFunctionNesting ChildPath(SqlExpression parent, int position)
    {
        // WindowChildren yields the function's operands first, skipping its node,
        // then the specification. Only those first operands cross two levels.
        if (parent is SqlWindowExpression { Function: var call } &&
            position < call.Arguments.Count + call.OrderBy.Count + (call.Filter is null ? 0 : 1))
        { return Descend(2); }
        return Descend();
    }

    internal void Validate(int expressionNestingLimit, Location? location)
    {
        if (_subqueries > 32)
        { throw new SqlPlanningException("CK00001", ErrorMessages.SubqueryNestingDepth, location); }
        if (_expressions > expressionNestingLimit)
        {
            throw new SqlPlanningException("CS00006", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.NestingLimitDiagnosticDiagnostic, _expressions, expressionNestingLimit), location);
        }
    }

    // Bodies bind in dependency order. Accumulate the longest path in each dimension
    // using the already measured callee, so shared subtrees never expand recursively.
    internal static SqlFunctionNesting Measure(SqlExpression expression, IReadOnlyList<string> calls, SqlFunctionCatalog catalog)
    {
        int expressions = expression is SqlSubqueryExpression scalarBody
            ? 1 + new SqlQueryStatement(scalarBody.Select).ExpressionNestingDepth : 0;
        int subqueries = 0, index = 0;
        Visit(expression, default);
        return new(expressions, subqueries);

        void Include(SqlFunctionNesting path)
        {
            expressions = Math.Max(expressions, path._expressions);
            subqueries = Math.Max(subqueries, path._subqueries);
        }

        // Match the stored overload vector in SqlViewQuery.Nodes order.
        void Visit(SqlExpression node, SqlFunctionNesting outer)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            var path = outer.Descend();
            Include(path);
            if (node is SqlFunctionCallExpression call && !SqlStandardLibrary.IsEvaluatorForm(call.FunctionName) &&
                !SqlStandardLibrary.IsGrouping(call.FunctionName) && index < calls.Count)
            {
                string key = calls[index++];
                if (catalog.TryGetOverloads(call.FunctionName, out var overloads))
                {
                    foreach (var candidate in overloads)
                    {
                        if (candidate is SqlExpressionFunction function &&
                            SqlDefinitionBinder.Key(function).Equals(key, StringComparison.OrdinalIgnoreCase))
                        {
                            Include(path.Combine(function.Nesting));
                            break;
                        }
                    }
                }
            }
            var query = node switch
            {
                SqlSubqueryExpression scalar => scalar.Select,
                SqlExistsExpression exists => exists.Subquery,
                SqlInExpression member => member.Subquery,
                SqlQuantifiedComparisonExpression quantified => quantified.Subquery,
                _ => null,
            };
            if (query is not null) { VisitQuery(query, outer.Subquery()); }
            int position = 0;
            foreach (var child in SqlPlanner.Children(node)) { Visit(child, outer.ChildPath(node, position++)); }
        }

        void VisitQuery(SqlQueryBodyExpression query, SqlFunctionNesting path)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            foreach (var cte in query.CommonTables) { VisitQuery(cte.Body, path); }
            if (query is SqlSetOperationExpression set)
            {
                VisitQuery(set.Left, path.Descend());
                VisitQuery(set.Right, path.Descend());
            }
            if (query is SqlSelectExpression select)
            {
                foreach (var relation in SqlViewQuery.Relations(select.From))
                {
                    if (relation is SqlDerivedTableReference derived) { VisitQuery(derived.Query, path.Subquery()); }
                    else if (relation is SqlTableFunctionReference function)
                    {
                        if (function.JsonTable is not null || SqlTableFunctions.IsRegistered(function.Call.FunctionName))
                        {
                            foreach (var argument in function.Call.Arguments) { Visit(argument, path.Descend()); }
                        }
                        else { Visit(function.Call, path); }
                    }
                    else if (relation is SqlValuesReference values)
                    {
                        foreach (var row in values.Rows)
                        { foreach (var value in row) { Visit(value, path); } }
                    }
                }
            }
            foreach (var root in SqlViewQuery.Expressions(query)) { Visit(root, path); }
        }
    }

    // The statement walk knows the path to a call. Only the typed binder knows
    // its overload. Join the two during synchronous planning and restore the
    // previous state on reentry. Ordinary statements allocate no call-site map.
    [ThreadStatic] private static int _limit;
    [ThreadStatic] private static Dictionary<SqlFunctionCallExpression, SqlFunctionNesting>? _sites;
    [ThreadStatic] private static SqlFunctionNesting _measured;

    internal void Record(SqlFunctionCallExpression call, SqlPlanner planner)
    {
        planner.UsesSqlFunctions = true;
        if (_limit != 0) { (_sites ??= new(ReferenceEqualityComparer.Instance))[call] = this; }
    }

    internal void ValidateCall(SqlFunctionCallExpression call)
    {
        if (_sites is not null && _sites.TryGetValue(call, out var path))
        { path.Combine(this).Charge(call.Location); }
    }

    internal void ChargeView(int subqueryDepth)
    {
        if (_limit != 0 && _expressions != 0)
        { new SqlFunctionNesting(subqueryDepth, subqueryDepth).Combine(this).Charge(null); }
    }

    private void Charge(Location? location)
    {
        Validate(_limit, location);
        _measured = new(Math.Max(_expressions, _measured._expressions), Math.Max(_subqueries, _measured._subqueries));
    }

    [DebuggerDisplay("SQL function planning scope")]
    [DebuggerTypeProxy(typeof(PlanningScope.DebugView))]
    internal readonly struct PlanningScope : IDisposable
    {
        private readonly int _previousLimit;
        private readonly Dictionary<SqlFunctionCallExpression, SqlFunctionNesting>? _previousSites;
        private readonly SqlFunctionNesting _previousMeasured;
        internal SqlFunctionNesting Measured => _measured;

        internal PlanningScope(int limit)
        {
            _previousLimit = _limit;
            _previousSites = _sites;
            _previousMeasured = _measured;
            _limit = limit;
            _sites = null;
            _measured = default;
        }
        public void Dispose()
        {
            _limit = _previousLimit;
            _sites = _previousSites;
            _measured = _previousMeasured;
        }
        private sealed class DebugView { public DebugView(PlanningScope value) { _ = value; } }
    }

    private sealed class DebugView { public DebugView(SqlFunctionNesting value) { _ = value; } }
}
