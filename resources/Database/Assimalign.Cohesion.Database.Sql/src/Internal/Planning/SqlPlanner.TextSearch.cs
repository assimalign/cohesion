using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private SqlFullTextPath? SelectTextAccess(SqlCatalogTable table, SqlSelectExpression select,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> ordering, SqlBoundExpression? where,
        SqlExpressionEvaluator evaluator)
    {
        if (where is not (SqlBoundSpecialForm { Name: "@@" } or SqlBoundLogical { IsOr: false }) ||
            HasOuterAccessScope || ViewDefinitionBinding is not null || _queryScopes?.DeferQueryEvaluation == true)
        { return null; }
        var indexes = ViewImageState is { } image ? image.Snapshot.GetIndexes(table.ObjectId) : _catalog.GetPlanningIndexes(table.ObjectId);
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (index.Analyzer is null) { continue; }
            foreach (var term in SqlPredicateImplication.Conjuncts(where))
            {
                if (term is not SqlBoundSpecialForm { Name: "@@", Arguments: [SqlBoundSpecialForm vector, SqlBoundSpecialForm query] }
                    || !Independent(query) || !IndexedColumn(vector, index, table, out int column)) { continue; }

                bool top = false, density = false;
                if (ReferenceEquals(term, where) && index.ColumnNames.Count == 1 && !select.IsDistinct &&
                    select.DistinctOn.Count == 0 && select.Limit is not null && select.Offset is null &&
                    ordering is [{ IsDescending: true }] && _subquerySlots.Count == 0)
                {
                    var key = ordering[0].Key;
                    if (key is SqlBoundSlot slot && (uint)(slot.Ordinal - table.Columns.Count) < (uint)projections.Count)
                    { key = projections[slot.Ordinal - table.Columns.Count].Value; }
                    density = key is SqlBoundSpecialForm { Name: "TS_RANK_CD" };
                    top = key is SqlBoundSpecialForm { Name: "TS_RANK" or "TS_RANK_CD", Arguments: [SqlBoundSpecialForm ranked, var rankedQuery] } &&
                        IndexedColumn(ranked, index, table, out _) && SameQuery(query, rankedQuery) &&
                        !AnyRequiresRuntimeEvaluation(select.Columns, evaluator);
                }
                return new SqlFullTextPath(index, column, query, top, density);
            }
        }
        return null;
    }

    // A loop, not a lambda: a lambda over the evaluator parameter allocates its closure on every
    // call of the method, also when no text index applies.
    private bool AnyRequiresRuntimeEvaluation(IReadOnlyList<SqlSelectColumn> columns, SqlExpressionEvaluator evaluator)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (RequiresRuntimeEvaluation(columns[i].Expression, evaluator)) { return true; }
        }
        return false;
    }

    private static bool IndexedColumn(SqlBoundSpecialForm vector, SqlCatalogIndex index, SqlCatalogTable table, out int column)
    {
        column = -1;
        if (vector.Name != "TO_TSVECTOR" || vector.Arguments[^1] is not SqlBoundColumn input ||
            (uint)input.Ordinal >= (uint)table.Columns.Count) { return false; }
        string? config = vector.Arguments.Length == 1 ? "english" : (vector.Arguments[0] as SqlBoundConstant)?.Value as string;
        if (!index.Analyzer!.Name.Equals(config, StringComparison.OrdinalIgnoreCase)) { return false; }
        for (int i = 0; i < index.ColumnNames.Count; i++)
        {
            if (index.ColumnNames[i].Equals(table.Columns[input.Ordinal].Name, StringComparison.OrdinalIgnoreCase))
            { column = i; return true; }
        }
        return false;
    }

    private static bool Independent(SqlBoundExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlBoundConstant or SqlBoundParameter => true,
            SqlBoundSpecialForm special => special.Arguments.TrueForAll(Independent),
            SqlBoundCall call => call.Function.Volatility == SqlFunctionVolatility.Immutable && call.Arguments.TrueForAll(Independent),
            SqlBoundBinary binary => Independent(binary.Left) && Independent(binary.Right),
            SqlBoundCast cast => Independent(cast.Operand) && !cast.Target.IsDomain,
            SqlBoundCoalesce coalesce => coalesce.Arguments.TrueForAll(Independent),
            SqlBoundUnary unary => Independent(unary.Operand),
            _ => false,
        };
    }

    private static bool SameQuery(SqlBoundExpression left, SqlBoundExpression right)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (left is SqlBoundParameter a && right is SqlBoundParameter b) { return a.Name == b.Name; }
        if (left is SqlBoundConstant x && right is SqlBoundConstant y) { return Equals(x.Value, y.Value); }
        if (left is not SqlBoundSpecialForm first || right is not SqlBoundSpecialForm second ||
            first.Name != second.Name || first.Arguments.Length != second.Arguments.Length) { return false; }
        for (int i = 0; i < first.Arguments.Length; i++)
        { if (!SameQuery(first.Arguments[i], second.Arguments[i])) { return false; } }
        return true;
    }
}
