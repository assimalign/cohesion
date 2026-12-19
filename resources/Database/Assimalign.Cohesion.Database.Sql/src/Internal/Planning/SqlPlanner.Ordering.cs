using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private static bool NullsFirst(SqlOrderByColumn order) => order.NullPlacement switch
    {
        SqlNullPlacement.First => true,
        SqlNullPlacement.Last => false,
        _ => !order.IsDescending,
    };

    /// <summary>
    /// Binds ORDER BY and DISTINCT ON names and ordinals after wildcard expansion.
    /// Only explicit aliases are visible inside a larger key expression.
    /// </summary>
    private Dictionary<SqlExpression, int> BindOrderByProjections(
        SqlSelectExpression select, IReadOnlyList<SqlProjection> projections, int wildcardColumnCount, SqlExpressionEvaluator scope)
    {
        var aliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int projectionIndex = 0;
        foreach (var column in select.Columns)
        {
            if (column.Expression is not (SqlStarExpression or SqlQualifiedStarExpression) && column.Alias is { } alias)
            {
                // Nested references retain the explicit-alias ambiguity rule.
                if (!aliases.TryAdd(alias, projectionIndex))
                {
                    aliases[alias] = -1;
                }
            }
            projectionIndex += column.Expression is SqlStarExpression ? wildcardColumnCount
                : column.Expression is SqlQualifiedStarExpression star ? QualifiedStarColumns(scope, star, out _).Count : 1;
        }

        var slots = new Dictionary<SqlExpression, int>();
        foreach (var order in select.OrderBy) { BindTerm(order.Expression); }
        for (int i = 0; i < select.DistinctOn.Count; i++) { BindTerm(select.DistinctOn[i]); }
        return slots;

        void BindTerm(SqlExpression expression)
        {
            if (expression is SqlColumnReferenceExpression { TableAlias: null, SchemaName: null } reference)
            {
                BindOutputName(reference);
                return;
            }
            var literal = expression as SqlLiteralExpression;
            bool negative = expression is SqlUnaryExpression
            {
                Operator: SqlUnaryOperator.Negate, Operand: SqlLiteralExpression,
            };
            if (negative)
            {
                literal = (SqlLiteralExpression)((SqlUnaryExpression)expression).Operand;
            }
            if (literal is { LiteralType: SqlLiteralType.Integer or SqlLiteralType.Float })
            {
                string text = negative ? $"-{literal.Value}" : literal.Value;
                if (literal.LiteralType != SqlLiteralType.Integer)
                {
                    throw new SqlPlanningException("CS02018", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BindOrderByProjectionsSqlPlanning, text), expression.Location);
                }
                if (negative || literal.Value.TrimStart('0').Length == 0)
                {
                    throw new SqlPlanningException("CS02018", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BindOrderByProjectionsSqlPlanning2, text), expression.Location);
                }
                if (!int.TryParse(literal.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal)
                    || ordinal > projections.Count)
                {
                    throw new SqlPlanningException("CS02018", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.BindOrderByProjectionsSqlPlanning3, text, projections.Count), expression.Location);
                }
                slots.Add(expression, ordinal - 1);
            }
            else
            {
                BindAliases(expression);
            }
        }

        void BindOutputName(SqlColumnReferenceExpression reference)
        {
            // As in findTargetlistEntrySQL92, keep the first matching target if all
            // matches denote the same expression. Unused duplicate names are harmless.
            string name = reference.ColumnName;
            int first = -1;
            for (int i = 0; i < projections.Count; i++)
            {
                if (!string.Equals(projections[i].Name, name, StringComparison.OrdinalIgnoreCase)) { continue; }
                if (first < 0) { first = i; }
                else if (!SameOrderingOutput(projections[first], projections[i]))
                {
                    string message = aliases.TryGetValue(name, out int alias) && alias < 0
                        ? ErrorMessages.OrderByAliasAmbiguous : ErrorMessages.OrderByOutputAmbiguous;
                    throw new SqlPlanningException("CS01019", string.Format(CultureInfo.CurrentCulture, message, name), reference.Location);
                }
            }
            if (first < 0) { return; }

            // A simple pass-through or bare group key already reads exactly this
            // value. Avoid building a second row for it. DISTINCT ON needs the
            // target index even when another output reads the same column.
            var projection = projections[first];
            if (select.DistinctOn.Count == 0 && !aliases.ContainsKey(name) &&
                (projection.ColumnOrdinal is not null && scope.RelationBindings is null ||
                 projection.Expression is SqlColumnReferenceExpression { TableAlias: null, SchemaName: null } column &&
                    string.Equals(column.ColumnName, name, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }
            slots.Add(reference, first);
        }

        bool SameOrderingOutput(SqlProjection left, SqlProjection right)
        {
            if (left.Expression is { } a && right.Expression is { } b)
            {
                return SameOrderingExpression(a, b, scope, projections);
            }
            // A cast or COLLATE can evaluate to its operand but is a distinct target.
            // Only column references can match an expanded wildcard column.
            if (left.Expression is not (null or SqlColumnReferenceExpression) ||
                right.Expression is not (null or SqlColumnReferenceExpression)) { return false; }
            if (left.ColumnOrdinal is int x && right.ColumnOrdinal is int y) { return x == y; }
            return SameColumnValue(ProjectionValue(left), ProjectionValue(right));
        }

        void BindAliases(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlColumnReferenceExpression { TableAlias: null, SchemaName: null } reference
                && aliases.TryGetValue(reference.ColumnName, out int index))
            {
                if (index < 0)
                {
                    throw new SqlPlanningException("CS01019", string.Format(CultureInfo.CurrentCulture, ErrorMessages.OrderByAliasAmbiguous, reference.ColumnName), reference.Location);
                }
                slots.Add(expression, index);
                return;
            }
            // Aggregate operands belong to the input scope, before projection.
            // Subquery SELECTs are also opaque to Children and bind independently.
            if (expression is SqlFunctionCallExpression call && IsAggregate(call))
            {
                return;
            }
            foreach (var child in Children(expression))
            {
                BindAliases(child);
            }
        }
    }
}
