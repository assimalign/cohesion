using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;

/// <summary>
/// Represents a parsed SELECT statement.
/// </summary>
public sealed class SqlSelectExpression : SqlQueryBodyExpression
{
    private object _grouping;

    /// <summary>
    /// Initializes a new <see cref="SqlSelectExpression"/>.
    /// </summary>
    /// <param name="columns">The columns in the SELECT list.</param>
    /// <param name="from">The comma-separated FROM join trees.</param>
    /// <param name="where">The WHERE filter expression.</param>
    /// <param name="groupBy">The GROUP BY expressions and grouping elements.</param>
    /// <param name="having">The HAVING filter expression.</param>
    /// <param name="orderBy">The ORDER BY columns.</param>
    /// <param name="limit">The LIMIT expression.</param>
    /// <param name="offset">The OFFSET expression.</param>
    /// <param name="isDistinct">Whether DISTINCT was specified.</param>
    /// <param name="text">The raw statement text.</param>
    /// <param name="location">The source location.</param>
    /// <param name="limitSyntaxKind">The spelling that supplied the row limit.</param>
    /// <param name="isGroupByDistinct">Whether duplicate expanded grouping sets are removed.</param>
    /// <param name="windows">The optional named windows in declaration order.</param>
    /// <param name="distinctOn">The optional DISTINCT ON key expressions in written order.</param>
    internal SqlSelectExpression(
        IReadOnlyList<SqlSelectColumn> columns,
        IReadOnlyList<SqlFromItem> from,
        SqlExpression? where,
        IReadOnlyList<SqlExpression> groupBy,
        SqlExpression? having,
        IReadOnlyList<SqlOrderByColumn> orderBy,
        SqlExpression? limit,
        SqlExpression? offset,
        bool isDistinct,
        string? text,
        Location? location,
        SqlLimitSyntaxKind? limitSyntaxKind = null,
        bool isGroupByDistinct = false, IReadOnlyList<SqlNamedWindow>? windows = null,
        IReadOnlyList<SqlExpression>? distinctOn = null)
        : base(text, location)
    {
        Columns = columns;
        From = from;
        Where = where;
        _grouping = distinctOn is { Count: > 0 } ? new DistinctOnClause(groupBy, windows ?? [], distinctOn) :
            windows is { Count: > 0 } ? new WindowClause(groupBy, windows) : groupBy;
        IsGroupByDistinct = isGroupByDistinct;
        Having = having;
        OrderBy = orderBy;
        Limit = limit;
        LimitSyntaxKind = limit is null ? null : limitSyntaxKind ?? SqlLimitSyntaxKind.Limit;
        Offset = offset;
        IsDistinct = isDistinct || _grouping is DistinctOnClause;

        int depth = System.Math.Max(SqlExpression.DepthOf(where), SqlExpression.DepthOf(having));
        depth = System.Math.Max(depth, System.Math.Max(SqlExpression.DepthOf(limit), SqlExpression.DepthOf(offset)));
        depth = System.Math.Max(depth, SqlExpression.DepthOf(groupBy));
        depth = System.Math.Max(depth, SqlExpression.DepthOf(distinctOn));
        foreach (var column in columns)
        {
            depth = System.Math.Max(depth, column.Expression.Depth);
        }
        foreach (var item in from)
        {
            depth = System.Math.Max(depth, GroupDepth(item.Table));
            if (item.Table is SqlDerivedTableReference derived)
            {
                depth = System.Math.Max(depth, 1 + derived.Query.ExpressionDepth);
            }
            foreach (var join in item.Joins)
            {
                depth = System.Math.Max(depth, GroupDepth(join.Table));
                if (join.Table is SqlDerivedTableReference joined)
                {
                    depth = System.Math.Max(depth, 1 + joined.Query.ExpressionDepth);
                }
                depth = System.Math.Max(depth, SqlExpression.DepthOf(join.Condition));
            }
        }
        foreach (var order in orderBy)
        {
            depth = System.Math.Max(depth, order.Expression.Depth);
        }

        foreach (var window in Windows) { depth = System.Math.Max(depth, window.Specification.ExpressionDepth); }
        ExpressionDepth = depth;
    }

    private static int GroupDepth(SqlRelationReference reference)
    {
        if (reference is SqlDerivedTableReference derived) { return 1 + derived.Query.ExpressionDepth; }
        if (reference is SqlTableFunctionReference function) { return function.Call.Depth; }
        if (reference is SqlValuesReference values)
        {
            int rowDepth = 0;
            foreach (var row in values.Rows) { rowDepth = System.Math.Max(rowDepth, SqlExpression.DepthOf(row)); }
            return rowDepth;
        }
        if (reference is not SqlJoinedTableReference group) { return 0; }
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        int depth = GroupDepth(group.Item.Table);
        foreach (var join in group.Item.Joins)
        {
            depth = System.Math.Max(depth, System.Math.Max(GroupDepth(join.Table), SqlExpression.DepthOf(join.Condition)));
        }
        return depth + 1;
    }

    /// <summary>
    /// Gets the columns in the SELECT list.
    /// </summary>
    public IReadOnlyList<SqlSelectColumn> Columns { get; }

    /// <summary>
    /// Gets the comma-separated FROM join trees; JOIN binds more tightly than comma.
    /// </summary>
    public IReadOnlyList<SqlFromItem> From { get; }


    /// <summary>
    /// Gets the WHERE filter expression, if present.
    /// </summary>
    public SqlExpression? Where { get; }

    /// <summary>
    /// Gets the GROUP BY expressions and grouping elements.
    /// </summary>
    public IReadOnlyList<SqlExpression> GroupBy => _grouping is WindowClause clause ? clause.GroupBy : (IReadOnlyList<SqlExpression>)_grouping;

    /// <summary>Gets the named windows, in declaration order.</summary>
    public IReadOnlyList<SqlNamedWindow> Windows => (_grouping as WindowClause)?.Windows ?? [];

    private record WindowClause(IReadOnlyList<SqlExpression> GroupBy, IReadOnlyList<SqlNamedWindow> Windows);

    private sealed record DistinctOnClause : WindowClause
    {
        public DistinctOnClause(IReadOnlyList<SqlExpression> groupBy, IReadOnlyList<SqlNamedWindow> windows,
            IReadOnlyList<SqlExpression> keys) : base(groupBy, windows)
        {
            Keys = keys;
        }

        public IReadOnlyList<SqlExpression> Keys { get; }
    }

    /// <summary>Gets whether GROUP BY DISTINCT removes duplicate expanded grouping sets.</summary>
    public bool IsGroupByDistinct { get; }

    /// <summary>
    /// Gets the HAVING filter expression, if present.
    /// </summary>
    public SqlExpression? Having { get; }

    /// <summary>
    /// Gets whether DISTINCT was specified.
    /// </summary>
    public bool IsDistinct { get; }

    /// <summary>
    /// Gets the DISTINCT ON key expressions in written order, or an empty list when the clause is absent.
    /// </summary>
    public IReadOnlyList<SqlExpression> DistinctOn => (_grouping as DistinctOnClause)?.Keys ?? [];

    /// <summary>
    /// Gets the FOR UPDATE or FOR SHARE clause, or null for an ordinary SELECT.
    /// </summary>
    public SqlLockingClause? Locking => (_grouping as LockedSelect)?.Clause;

    // DISTINCT and locking are mutually exclusive. Keep the same per-SELECT layout
    // and retain any named windows, even when the SELECT has no window calls.
    internal void SetLocking(SqlLockingClause clause) => _grouping = new LockedSelect(GroupBy, Windows, clause);

    private sealed record LockedSelect : WindowClause
    {
        internal LockedSelect(IReadOnlyList<SqlExpression> groupBy, IReadOnlyList<SqlNamedWindow> windows,
            SqlLockingClause clause) : base(groupBy, windows)
        {
            Clause = clause;
        }

        internal SqlLockingClause Clause { get; }
    }
}
