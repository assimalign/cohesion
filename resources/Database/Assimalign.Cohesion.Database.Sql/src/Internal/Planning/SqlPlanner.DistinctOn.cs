using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private IReadOnlyList<SqlBoundOrdering> BindSelectOrdering(SqlSelectExpression select, SqlExpressionEvaluator scope,
        IReadOnlyList<SqlProjection> projections, Dictionary<SqlExpression, int> outputs, int width)
    {
        if (select.IsDistinct && select.DistinctOn.Count == 0)
        {
            for (int i = 0; i < projections.Count; i++)
            {
                SqlSpatial.RequireComparable(projections[i].Type);
                projections[i].Metadata?.Collation.Require();
            }
        }
        return select.DistinctOn.Count == 0 ? BindOrdering(select.OrderBy, scope.ForOrdering(projections, outputs, width),
            projections: projections, width: width)
            : BindDistinctOnOrdering(select, projections, outputs, scope, width);
    }

    private SqlDistinctOnOrdering BindDistinctOnOrdering(SqlSelectExpression select, IReadOnlyList<SqlProjection> projections,
        Dictionary<SqlExpression, int> outputs, SqlExpressionEvaluator scope, int width)
    {
        // SQL92 matches an entire expression to the first equivalent target entry. An
        // ordinal or explicit alias can instead select a different, identical projection.
        foreach (var key in select.DistinctOn) { ResolveTarget(key); }
        foreach (var order in select.OrderBy) { ResolveTarget(order.Expression); }
        var orderingScope = scope.ForOrdering(projections, outputs, width);
        var keys = new List<SqlExpression>();
        foreach (var expression in select.DistinctOn)
        {
            if (!keys.Exists(key => Same(key, expression))) { keys.Add(expression); }
        }

        // PostgreSQL parse_clause.c, transformDistinctOnClause: adopt the written order of
        // matching terms. Missing terms can be appended only before any unrelated term.
        var result = new SqlDistinctOnOrdering(keys.Count);
        var used = new bool[keys.Count];
        int matched = 0;
        foreach (var order in select.OrderBy)
        {
            int index = keys.FindIndex(key => Same(key, order.Expression));
            if (index >= 0)
            {
                if (used[index]) { continue; }
                used[index] = true;
                matched++;
            }
            else if (matched < keys.Count)
            {
                throw new SqlPlanningException("CS01074", ErrorMessages.DistinctOnOrderingMismatch, KeyLocation(order.Expression));
            }
            Add(order.Expression, order.IsDescending, NullsFirst(order));
        }
        for (int i = 0; i < keys.Count; i++)
        {
            if (!used[i]) { Add(keys[i], descending: false, nullsFirst: true); }
        }
        return result;

        void Add(SqlExpression expression, bool descending, bool nullsFirst)
        {
            if (orderingScope.HasOutputValues) { ValidateOrderingCalls(expression, orderingScope); }
            var value = orderingScope.Bind(expression, out var collation);
            orderingScope.RequireComparable(expression, value);
            int slot = OutputKey(value, projections, width);
            result.Add(new SqlBoundOrdering(value, descending, nullsFirst, collation,
                orderingScope.StaticTypeOf(expression), slot,
                SqlPlanExecutor.ApplicationKey(slot < 0 ? value : projections[slot].Value)));
            result.HasComputedColumn |= value is SqlBoundColumn && UnwrapCollation(expression) is not SqlColumnReferenceExpression;
        }

        void ResolveTarget(SqlExpression expression)
        {
            if (outputs.ContainsKey(expression)) { return; }
            for (int i = 0; i < projections.Count; i++)
            {
                var projection = projections[i];
                bool matches = projection.Expression is { } target
                    ? SameOrderingExpression(expression, target, scope, projections, outputs)
                    : expression is SqlColumnReferenceExpression column && SameColumnValue(ColumnValue(column, scope), ProjectionValue(projection));
                if (matches) { outputs.Add(expression, i); return; }
            }
        }

        bool Same(SqlExpression left, SqlExpression right)
            => SameOrderingExpression(left, right, scope, projections, outputs, outputs);
    }

    // Only ordering keys can contain output references. Once a side resolves to a
    // target expression, its children bind entirely in the input scope.
    private static bool SameOrderingExpression(SqlExpression left, SqlExpression right, SqlExpressionEvaluator scope,
        IReadOnlyList<SqlProjection> projections, Dictionary<SqlExpression, int>? leftOutputs = null,
        Dictionary<SqlExpression, int>? rightOutputs = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (leftOutputs is not null && rightOutputs is not null &&
            leftOutputs.TryGetValue(left, out int l) && rightOutputs.TryGetValue(right, out int r))
        { return l == r; }
        var leftValue = ResolveOutput(ref left, ref leftOutputs);
        var rightValue = ResolveOutput(ref right, ref rightOutputs);
        if (leftValue is not null || rightValue is not null ||
            left is SqlColumnReferenceExpression && right is SqlColumnReferenceExpression)
        {
            leftValue ??= left is SqlColumnReferenceExpression a ? ColumnValue(a, scope) : null;
            rightValue ??= right is SqlColumnReferenceExpression b ? ColumnValue(b, scope) : null;
            return leftValue is not null && SameColumnValue(leftValue, rightValue);
        }
        if (ReferenceEquals(left, right)) { return true; }
        if (left is SqlLiteralExpression { LiteralType: SqlLiteralType.Integer or SqlLiteralType.Float } number &&
            right is SqlLiteralExpression other && number.LiteralType == other.LiteralType)
        {
            // Leading zeros do not change the literal. Preserve its type and scale.
            return number.Value.AsSpan().TrimStart('0').SequenceEqual(other.Value.AsSpan().TrimStart('0'));
        }
        if (!SameGroupNode(left, right, scope)) { return false; }
        using var aChildren = Children(left).GetEnumerator();
        using var bChildren = Children(right).GetEnumerator();
        while (aChildren.MoveNext())
        {
            if (!bChildren.MoveNext() || !SameOrderingExpression(aChildren.Current, bChildren.Current, scope, projections,
                leftOutputs, rightOutputs)) { return false; }
        }
        return !bChildren.MoveNext();

        SqlBoundExpression? ResolveOutput(ref SqlExpression expression, ref Dictionary<SqlExpression, int>? outputs)
        {
            if (outputs is null || !outputs.TryGetValue(expression, out int index)) { return null; }
            var projection = projections[index];
            outputs = null;
            if (projection.Expression is { } target) { expression = target; return null; }
            return ProjectionValue(projection);
        }
    }

    private static SqlBoundExpression ColumnValue(SqlColumnReferenceExpression column, SqlExpressionEvaluator scope)
    {
        int ordinal = scope.ResolveColumn(column);
        if (ordinal < 0) { return scope.Bind(column); }
        return column.TableAlias is null && column.SchemaName is null && scope.MergedColumn(ordinal) is { } merged
            ? merged.Value : scope.BindSourceColumn(ordinal);
    }

    private static SqlBoundExpression? ProjectionValue(SqlProjection projection)
        => projection.ColumnOrdinal is int ordinal ? new SqlBoundColumn(ordinal) : projection.Value;

    private static bool SameColumnValue(SqlBoundExpression? a, SqlBoundExpression? b) => (a, b) switch
    {
        (SqlBoundVirtualColumn a1, SqlBoundVirtualColumn b1) => a1.Ordinal == b1.Ordinal,
        (SqlBoundColumn x, SqlBoundColumn y) => x.Ordinal == y.Ordinal,
        (SqlBoundOuterColumn x, SqlBoundOuterColumn y) => x.Reference.Scope == y.Reference.Scope
            && SameColumnValue(x.Reference.Value, y.Reference.Value),
        (SqlBoundSlot x, SqlBoundSlot y) => x.Ordinal == y.Ordinal,
        _ => a is not null && ReferenceEquals(a, b),
    };

    private static Location? KeyLocation(SqlExpression expression)
    {
        // Arithmetic nodes locate their operator, COLLATE locates its suffix. Report the
        // whole offending term without changing the spans used by other diagnostics.
        var location = expression.Location;
        if (location is null) { return null; }
        int start = location.Start, end = location.End;
        foreach (var node in WalkSubqueries(expression))
        {
            if (node.Location is not { } part) { continue; }
            start = Math.Min(start, part.Start);
            end = Math.Max(end, part.End);
        }
        return Location.Create(location.StartLine, location.EndLine, start, end);
    }

    private static SqlDistinctOnPlan PlanDistinctOn(SqlRelationPlan input)
    {
        var (orderBy, limit, offset) = input switch
        {
            SqlSelectPlan p => (p.OrderBy, p.Limit, p.Offset),
            SqlJoinPlan p => (p.OrderBy, p.Limit, p.Offset),
            SqlConstantPlan p => (p.OrderBy, p.Limit, p.Offset),
            SqlSystemViewPlan p => (p.OrderBy, p.Limit, p.Offset),
            SqlGroupPlan p => (p.OrderBy, p.Limit, p.Offset),
            SqlWindowAggregatePlan p => (p.OrderBy, p.Limit, p.Offset),
            _ => throw new UnreachableException(),
        };
        var ordering = (SqlDistinctOnOrdering)orderBy;
        var visible = input.OutputProjections;
        var columns = new List<SqlProjection>(visible);
        var keySlots = new int[ordering.KeyCount];
        for (int i = 0; i < keySlots.Length; i++)
        {
            keySlots[i] = columns.Count;
            // The collector writes the evaluated sort key into this private column before
            // handing its row to either the fitting sort or the external sorter.
            columns.Add(new SqlProjection("", null, null, DatabaseType.Null)
                { Value = SqlBoundConstant.Null, Collation = ordering[i].Collation });
        }
        input = input switch
        {
            SqlSelectPlan p => p with { Projections = columns, IsDistinct = false, Limit = null, Offset = null },
            SqlJoinPlan p => p with { Projections = columns, IsDistinct = false, Limit = null, Offset = null },
            SqlConstantPlan p => p with { Projections = columns, IsDistinct = false, Limit = null, Offset = null },
            SqlSystemViewPlan p => p with { Projections = columns, IsDistinct = false, Limit = null, Offset = null },
            SqlGroupPlan p => p with { Projections = columns, IsDistinct = false, Limit = null, Offset = null },
            SqlWindowAggregatePlan p => p with { Projections = columns, IsDistinct = false, Limit = null, Offset = null },
            _ => throw new UnreachableException(),
        };
        return new SqlDistinctOnPlan(input, visible, keySlots, limit, offset);
    }
}
