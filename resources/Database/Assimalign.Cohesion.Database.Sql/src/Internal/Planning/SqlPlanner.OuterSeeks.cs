using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // The access path of the one table of a query that may be a subquery.
    private SqlAccessPath SelectAccessPath(SqlCatalogTable table, SqlExpression? written, SqlBoundExpression? where,
        SqlExpressionEvaluator scope)
        => HasOuterAccessScope ? SelectOuterAccess(table, SelectAccessPath(table, written, scope), where)
            : SelectAccessPath(table, written);

    private SqlAccessPath SelectOuterAccess(SqlCatalogTable table, SqlAccessPath path, SqlBoundExpression? where)
        => where is null ? path : SelectOuterAccess(table, path, SqlPredicateImplication.Conjuncts(where), 0);

    /// <summary>
    /// Prefers an index whose leading key columns equal values of an enclosing row, where the path for the
    /// constants in the same terms is a scan or uses a shorter key. The terms stay in the residual predicate.
    /// </summary>
    private SqlAccessPath SelectOuterAccess(SqlCatalogTable table, SqlAccessPath path, List<SqlBoundExpression> terms, int offset)
    {
        var constant = path as SqlIndexSeekPath;
        if (constant is null && path is not SqlScanPath || constant?.IsUniqueEquality == true || ViewDefinitionBinding is not null ||
            _inferringTableOutput && !_tableAsWithData || _commonTableState?.BindingUnused == true) { return path; }
        Dictionary<int, (SqlBoundExpression Value, bool ReadsOuter)>? keys = null;
        bool readsOuter = false;
        foreach (var term in terms)
        {
            if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality) { continue; }
            if (!TryAddOuterKey(table, equality.Left, equality.Right, equality.Collation, offset, ref keys, ref readsOuter))
            { TryAddOuterKey(table, equality.Right, equality.Left, equality.Collation, offset, ref keys, ref readsOuter); }
        }
        if (!readsOuter) { return path; }

        SqlOuterSeekPath? best = null;
        foreach (var index in IndexesByName(ReadIndexes(table.ObjectId)))
        {
            // An outer value proves nothing about the rows of a partial index.
            if (index.Posting is not null || index.Predicate is not null) { continue; }
            var prefix = new List<SqlBoundExpression>();
            bool usesOuter = false;
            foreach (string name in index.ColumnNames)
            {
                if (!keys!.TryGetValue(FindColumnOrdinal(table, name), out var key)) { break; }
                prefix.Add(key.Value);
                usesOuter |= key.ReadsOuter;
            }
            if (!usesOuter) { continue; }
            var candidate = new SqlOuterSeekPath(index, prefix, path);
            if (best is null || candidate.IsUniqueKey && !best.IsUniqueKey ||
                candidate.IsUniqueKey == best.IsUniqueKey && prefix.Count > best.Keys.Count) { best = candidate; }
        }
        if (best is null) { return path; }
        if (constant is null || best.IsUniqueKey || best.Keys.Count > constant.EqualityValues.Count) { return best; }
        // Costing counts the entries of the constant key and decides between the two.
        constant.Cost = new SqlOuterSeekCost(constant.Cost?.Alternatives ?? [constant], best);
        return constant;
    }

    /// <summary>
    /// Narrows each input by the equalities of its columns with values of an enclosing row, where a
    /// restriction on constants would narrow it. The input gets no filter for them.
    /// </summary>
    private void SelectOuterAccess(SqlJoinPlan plan, SqlJoinInput[] inputs, bool[] nullable)
    {
        var terms = new List<SqlBoundExpression>?[inputs.Length];
        Add(plan.Where, null);
        foreach (var step in plan.Steps) { Add(step.Condition, step); }
        for (int i = 0; i < inputs.Length; i++)
        {
            if (terms[i] is not { } list || plan.Bindings[i].Source.Table is not { } table) { continue; }
            inputs[i] = inputs[i] with { Access = SelectOuterAccess(table, inputs[i].Access, list, plan.Bindings[i].Offset) };
        }

        void Add(SqlBoundExpression? condition, SqlJoinStep? step)
        {
            foreach (var term in SqlPredicateImplication.Conjuncts(condition))
            {
                if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality ||
                    (equality.Left as SqlBoundColumn ?? equality.Right as SqlBoundColumn) is not { } column) { continue; }
                int binding = plan.Bindings.Count - 1;
                while (column.Ordinal < plan.Bindings[binding].Offset) { binding--; }
                if (step?.Kind == SqlJoinType.LeftOuter ? binding == step.Binding : !nullable[binding]) { (terms[binding] ??= []).Add(term); }
            }
        }
    }

    private bool TryAddOuterKey(SqlCatalogTable table, SqlBoundExpression column, SqlBoundExpression comparand, SqlBoundCollation collation,
        int offset, ref Dictionary<int, (SqlBoundExpression Value, bool ReadsOuter)>? keys, ref bool readsOuter)
    {
        if (column is not SqlBoundColumn key || key.Ordinal < offset || key.Ordinal >= offset + table.Columns.Count) { return false; }
        int local = key.Ordinal - offset;
        var metadata = table.Columns[local];
        bool outer = false;
        if (metadata.Type.ElementType is not null || OuterKeyType(comparand, ref outer) is not { } type ||
            !CanSeekJoinEquality(metadata.Type.Type, type)) { return false; }
        if (metadata.Type.Type is DatabaseType.String or DatabaseType.Character or DatabaseType.Json &&
            (!collation.IsFixed || collation.Resolve(null) != (metadata.Collation ?? _catalog.DefaultCollation))) { return false; }
        // A constant takes nothing away from the constant path. Two values for one column leave the first.
        if ((keys ??= []).TryAdd(local, (comparand, outer))) { readsOuter |= outer; }
        return true;
    }

    // The type of a value that a run of the subquery computes once, before its first row, from
    // enclosing rows, constants and parameters. Null for everything else, function calls included.
    private static DatabaseType? OuterKeyType(SqlBoundExpression expression, ref bool readsOuter)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case SqlBoundOuterColumn { Reference.Column.Type: { ElementType: null } type }:
                readsOuter = true;
                return type.Type;
            case SqlBoundConstant or SqlBoundParameter:
                return JoinRestrictionType(expression, [], []) is { } value and not DatabaseType.Null ? value : null;
            case SqlBoundUnary { Operator: SqlUnaryOperator.Negate or SqlUnaryOperator.Plus } sign:
                return ExactNumeric(OuterKeyType(sign.Operand, ref readsOuter));
            case SqlBoundBinary { Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply } binary:
                return ExactNumeric(OuterKeyType(binary.Left, ref readsOuter)) is { } left &&
                    ExactNumeric(OuterKeyType(binary.Right, ref readsOuter)) is not null ? left : null;
            case SqlBoundCast { Target: { IsDomain: false, Storage: { ElementType: null } target } } cast:
                return OuterKeyType(cast.Operand, ref readsOuter) is { } source &&
                    (cast.Casts[(int)source] is not { } conversion || SqlStandardCasts.Contains(conversion)) ? target.Type : null;
            default:
                return null;
        }

        static DatabaseType? ExactNumeric(DatabaseType? type) => type is { } known && CanSeekJoinEquality(DatabaseType.Decimal, known) ? known : null;
    }

    // What a subquery compares its key with may be computed while the statement is planned only if
    // that runs no function: the subquery may never run, and a recursive WITH runs it later.
    private bool IsWrittenValue(SqlExpression expression)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        return expression switch
        {
            SqlLiteralExpression or SqlParameterExpression => true,
            SqlUnaryExpression unary => IsWrittenValue(unary.Operand),
            SqlCollateExpression collate => IsWrittenValue(collate.Operand),
            SqlCastExpression cast => IsWrittenValue(cast.Operand) && _functions.Types.Resolve(cast.TargetType, out _) is { IsDomain: false },
            SqlBinaryExpression binary => IsWrittenValue(binary.Left) && IsWrittenValue(binary.Right),
            _ => false,
        };
    }
}
