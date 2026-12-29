using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private static int ListColumn(SqlBoundExpression expression, SqlSubqueryValues? frame)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlBoundLogical logical:
                foreach (var term in logical.Operands)
                {
                    int ordinal = ListColumn(term, frame);
                    if (ordinal >= 0) { return ordinal; }
                }
                return -1;
            case SqlBoundUnary unary: return ListColumn(unary.Operand, frame);
            case SqlBoundBooleanTest test: return ListColumn(test.Operand, frame);
            case SqlBoundIn { Candidates.Length: > 16, Operand: SqlBoundColumn key }: return key.Ordinal;
            case SqlBoundQuantifiedArrayComparison { Operand: SqlBoundColumn key, Array: SqlBoundArray { Items.Length: > 16 }
                or SqlBoundConstant { Value: SqlArray { Values.Length: > 16 } } }:
                return key.Ordinal;
            case SqlBoundInSubquery { Operand: SqlBoundColumn key } when frame is not null: return key.Ordinal;
            case SqlBoundQuantifiedComparison { Operand: SqlBoundColumn key } when frame is not null: return key.Ordinal;
            default: return -1;
        }
    }

    // Indexes on (a), (a,b), (a,c) share their sorted list for a if no
    // following column can extend its points. Each keeps its own order proof,
    // covering columns and cost. No prepared list survives a change of frame.
    internal static SqlKeySet? SharedPrefix(SqlCatalogTable table, SqlCatalogIndex index, SqlIndexSeekPath? best,
        List<SqlIndexSeekPath>? alternatives, SqlBoundExpression where, int offset)
    {
        if (best is null) { return null; }
        for (int i = 0; i < (alternatives?.Count ?? 1); i++)
        {
            var path = alternatives?[i] ?? best;
            if (path.Keys is not { Count: > 1, Depth: 1 } ||
                !string.Equals(index.ColumnNames[0], path.Index.ColumnNames[0], StringComparison.OrdinalIgnoreCase)) { continue; }
            if (path.Index.ColumnNames.Count > 1 && Array.Exists(path.Keys.Ranges!,
                static r => r.Start.Values?.Length > 1 || r.End.Values?.Length > 1)) { continue; }
            if (index.ColumnNames.Count > 1 && Mentions(where, offset + FindColumnOrdinal(table, index.ColumnNames[1])))
            { continue; }
            if (path.Index.KeyOrders[0] == index.KeyOrders[0]) { return path.Keys; }
            if (path.Keys.EqualityCount == 1 && Array.TrueForAll(path.Keys.Ranges!,
                static range => range.IsPoint && range.Start.Values![0] is not null))
            {
                // No NULL point needs to move. The two physical orders either
                // agree on all the points or put them in exactly reverse order.
                if ((((int)index.KeyOrders[0] ^ (int)path.Index.KeyOrders[0]) & 2) == 0) { return path.Keys; }
                var sorted = path.Keys.Encoded!;
                var reversed = new SqlKeyRange[sorted.Ranges.Length];
                for (int j = 0; j < reversed.Length; j++)
                {
                    var point = sorted.Ranges[j].Start;
                    byte[] bytes = (byte[])point.Bytes!.Clone();
                    SqlIndexKeyEncoding.ReverseNonNull(bytes);
                    reversed[reversed.Length - j - 1] = SqlKeyRange.Point(point with { Bytes = bytes });
                }
                return path.Keys with { Encoded = sorted with { Ranges = reversed } };
            }
        }
        return null;

        static bool Mentions(SqlBoundExpression term, int ordinal)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (term is SqlBoundColumn key) { return key.Ordinal == ordinal; }
            if (term is SqlBoundIn list) { return Mentions(list.Operand, ordinal); }
            foreach (var child in SqlPlanExecutor.BoundChildren(term))
            { if (Mentions(child, ordinal)) { return true; } }
            return false;
        }
    }
}
