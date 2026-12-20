using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents a SELECT or set operation wherever SQL accepts a query.</summary>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class SqlQueryBodyExpression : SqlQueryExpression
{
    private SqlSyntaxList<SqlCommonTableExpression> _commonTables = [];
    private SqlSyntaxList<SqlOrderByColumn> _orderBy = [];

    /// <summary>Initializes a query body.</summary>
    /// <param name="text">The raw query text.</param>
    /// <param name="location">The source location.</param>
    private protected SqlQueryBodyExpression(string? text, Location? location) : base(SqlQueryCommandType.Select, text, location) { }

    /// <summary>Gets the WITH definitions in declaration order.</summary>
    public IReadOnlyList<SqlCommonTableExpression> CommonTables => _commonTables;

    internal void SetCommonTables(SqlSyntaxList<SqlCommonTableExpression> definitions)
    {
        _commonTables = definitions;
        foreach (var definition in definitions) { ExpressionDepth = System.Math.Max(ExpressionDepth, definition.Body.ExpressionDepth); }
    }

    /// <summary>Gets the ordering of this query's result.</summary>
    public IReadOnlyList<SqlOrderByColumn> OrderBy => _orderBy;

    internal void SetOrderBy(SqlSyntaxList<SqlOrderByColumn> orderBy) => _orderBy = orderBy;

    /// <summary>Gets the optional row limit.</summary>
    public SqlExpression? Limit { get; internal set; }

    /// <summary>Gets the limit spelling; TOP belongs only to SELECT operands.</summary>
    public SqlLimitSyntaxKind? LimitSyntaxKind { get; internal set; }

    /// <summary>Gets the optional number of rows to skip.</summary>
    public SqlExpression? Offset { get; internal set; }

    internal int ExpressionDepth { get; set; }

    /// <inheritdoc />
    private protected override int ExpressionTreeDepth => ExpressionDepth;

    internal void IncludeTailDepth()
    {
        ExpressionDepth = System.Math.Max(ExpressionDepth, System.Math.Max(SqlExpression.DepthOf(Limit), SqlExpression.DepthOf(Offset)));
        foreach (var order in _orderBy) { ExpressionDepth = System.Math.Max(ExpressionDepth, order.Expression.Depth); }
    }
}
