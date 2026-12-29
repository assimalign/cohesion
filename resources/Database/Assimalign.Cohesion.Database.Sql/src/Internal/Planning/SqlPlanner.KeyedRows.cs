using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    /// <summary>
    /// Keeps the rows of a scan by key when the condition compares them with a row of an enclosing query.
    /// </summary>
    /// <remarks>
    /// A run that looks its rows up does not check the condition for the other ones, so it must not lose
    /// what such a check does. The terms are checked in written order and a false one ends the check. The
    /// keys and filters therefore come only from the terms before the first one that can fail or that has
    /// an effect: a row they leave out never reaches it.
    /// </remarks>
    private SqlAccessPath SelectKeyedRows(SqlCatalogTable table, SqlAccessPath path, SqlBoundExpression? where)
        => where is null || !CanKeepRows(path) ? path
            : KeyedRows(SqlPredicateImplication.Conjuncts(where).MapToArray(static term => (term, true)), table.Columns, 0, table.Columns.Count, null)
                ?.WithSource(path) ?? path;

    /// <summary>
    /// Does the same for each input of a join. ON conditions are checked before the WHERE condition.
    /// </summary>
    private void SelectKeyedRows(SqlJoinPlan plan, SqlJoinInput[] inputs, bool[] nullable)
    {
        for (int i = 0; i < inputs.Length; i++)
        {
            if (plan.Bindings[i].Source.Table is not { } table || !CanKeepRows(inputs[i].Access)) { continue; }
            var terms = new List<(SqlBoundExpression, bool)>();
            foreach (var step in plan.Steps)
            {
                // A LEFT join keeps a row of its left side that the condition refuses.
                bool restricts = step.Kind == SqlJoinType.LeftOuter ? i == step.Binding : !nullable[i];
                foreach (var term in SqlPredicateImplication.Conjuncts(step.Condition)) { terms.Add((term, restricts)); }
            }
            foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where)) { terms.Add((term, !nullable[i])); }
            int offset = plan.Bindings[i].Offset;
            if (KeyedRows(terms, plan.Columns, offset, offset + table.Columns.Count, IsDerivedText) is { } keyed)
            { inputs[i] = inputs[i] with { Access = keyed.WithSource(inputs[i].Access) }; }
        }

        // Stored text is valid. Text of a derived table can be invalid, and then its comparison fails.
        bool IsDerivedText(int ordinal) => IsText(plan.Columns[ordinal].Type) && plan.Bindings.Exists(binding => binding.Source.Derived is not null &&
            ordinal >= binding.Offset && ordinal < binding.Offset + binding.Source.Columns.Count);
    }

    private bool CanKeepRows(SqlAccessPath path)
        => (ReferenceEquals(path, SqlScanPath.Instance) || path is SqlIndexSeekPath { IsUniqueEquality: false }) && HasOuterAccessScope &&
            (!_inferringTableOutput || _tableAsWithData) && _commonTableState?.BindingUnused != true;

    private static SqlKeyedRowsPath? KeyedRows(IReadOnlyList<(SqlBoundExpression Term, bool Restricts)> terms,
        IReadOnlyList<SqlCatalogColumn> columns, int offset, int end, Func<int, bool>? canFail)
    {
        List<SqlRowKey> keys = [];
        List<SqlBoundExpression> filters = [];
        bool isWhole = true;
        foreach (var (term, restricts) in terms)
        {
            var read = new HashSet<int>();
            if (JoinRestrictionColumns(term, read, columns) && (canFail is null || !read.Exists(canFail)))
            {
                if (restricts && read.TrueForAll(IsLocal)) { filters.Add(term); }
            }
            else if (restricts && RowKey(term, columns, IsLocal) is { } key) { keys.Add(key); }
            else if (!CannotFail(term, columns, canFail))
            {
                isWhole = false;
                break;
            }
        }
        return keys.Count == 0 ? null : new SqlKeyedRowsPath(keys.ToArray(), filters.ToArray(), isWhole, offset);

        bool IsLocal(int ordinal) => ordinal >= offset && ordinal < end;
    }

    private static string KeyedRowsDetail(SqlKeyedRowsPath path, SqlCatalogTable table, SqlKeptScan? kept, bool isAnalyzed)
    {
        var keys = path.Keys.MapToArray(key => Text(key.Inner) + (key.MatchesNull ? " IS NOT DISTINCT FROM " : " = ") + OuterKey(key.Outer));
        string range = "";
        if (path is SqlKeyedIndexPath indexed)
        {
            string bounds = DescribeKeys(indexed.Seek);
            if (bounds.Length != 0) { range = "; " + bounds; }
            if (indexed.Seek is SqlPartialIndexSeekPath partial)
            { range += "; partial_predicate=" + partial.Index.Predicate + "; implied_by=" + partial.Proof; }
        }
        string detail = string.Join(" AND ", keys) + range + "; keeps_rows=from_second_run";
        return !isAnalyzed ? detail : $"{detail}; kept_rows={kept?.PeakRows ?? 0}" + (kept?.IsRefused == true ? "; kept_status=did_not_fit" : "");

        string Text(SqlBoundExpression value) => value is SqlBoundColumn column ? table.Columns[column.Ordinal - path.Offset].Name : "(expression)";
    }

    // Whether a join keeps its inputs depends on how often it runs, so only a run tells.
    private static string KeptJoinDetail(SqlKeptRows? kept, SqlJoinStep step)
    {
        if (kept?.FindJoin(step) is not { } join) { return ""; }
        return Text(join.Driver, "first") + Text(join.Inner, "inner");

        string Text(SqlKeyedRowsPath? path, string input) => path is null || kept.Find(path) is not { PeakRows: var rows, IsRefused: var refused } ? ""
            : $"; kept_{input}_rows={rows}" + (refused ? $"; kept_{input}_status=did_not_fit" : "");
    }

    private static SqlRowKey? RowKey(SqlBoundExpression term, IReadOnlyList<SqlCatalogColumn> columns, Func<int, bool> isLocal)
    {
        var (left, right, collation, matchesNull) = term switch
        {
            SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality => (equality.Left, equality.Right, equality.Collation, false),
            SqlBoundDistinct { IsNegated: true } same => (same.Left, same.Right, same.Collation, true),
            _ => default,
        };
        return left is null || right is null ? null
            : Key(left, right) ?? Key(right, left);

        SqlRowKey? Key(SqlBoundExpression inner, SqlBoundExpression outer)
        {
            var read = new HashSet<int>();
            // Two labels compare only when they are of one type.
            if (JoinRestrictionType(inner, read, columns) is not { } type || read.Count == 0 || !read.TrueForAll(isLocal) ||
                read.Exists(ordinal => columns[ordinal].Enum is not null)) { return null; }
            bool readsOuter = false;
            return Comparable(type, OuterKeyType(outer, ref readsOuter), collation) && readsOuter
                ? new SqlRowKey(inner, outer, collation.Resolve(null), matchesNull) : null;
        }
    }

    // Only a value the enclosing row holds: an expression would run again for every inner row.
    private static DatabaseType? OuterColumnType(SqlBoundOuterColumn outer)
        => outer.Reference is { Value: SqlBoundColumn or SqlBoundSlot, Column: { Enum: null, Type: { ElementType: null, Type: not DatabaseType.Null } type } }
            ? type.Type : null;

    // A comparison of both rows that is no key, such as a range. Text of a derived table, an enclosing
    // one included, can be invalid, and then its comparison fails.
    internal static bool CannotFail(SqlBoundExpression term, IReadOnlyList<SqlCatalogColumn> columns, Func<int, bool>? canFail)
    {
        return term switch
        {
            SqlBoundBinary binary when binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
                or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual
                => Comparable(TypeOf(binary.Left), TypeOf(binary.Right), binary.Collation),
            SqlBoundDistinct distinct => Comparable(TypeOf(distinct.Left), TypeOf(distinct.Right), distinct.Collation),
            SqlBoundIsNull test => TypeOf(test.Operand) is not null,
            _ => false,
        };

        DatabaseType? TypeOf(SqlBoundExpression operand)
        {
            if (operand is SqlBoundOuterColumn outer) { return OuterColumnType(outer) is { } known && !TextOrNull(known) ? known : null; }
            var read = new HashSet<int>();
            return JoinRestrictionType(operand, read, columns) is { } type && (canFail is null || !read.Exists(canFail)) ? type : null;
        }
    }
}
