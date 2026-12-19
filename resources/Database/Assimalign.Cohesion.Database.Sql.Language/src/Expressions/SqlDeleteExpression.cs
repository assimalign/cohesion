using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>
/// Represents a parsed DELETE statement.
/// </summary>
public sealed class SqlDeleteExpression : SqlQueryExpression
{
    private SqlSyntaxList<SqlCommonTableExpression> _commonTables = [];
    private readonly SqlSyntaxList<SqlFromItem> _using;
    private readonly SqlSyntaxList<SqlSelectColumn>? _returning;

    /// <summary>Gets the statement's WITH definitions, in declaration order.</summary>
    public IReadOnlyList<SqlCommonTableExpression> CommonTables => _commonTables;

    internal void SetCommonTables(SqlSyntaxList<SqlCommonTableExpression> definitions) => _commonTables = definitions;

    /// <summary>
    /// Initializes a new <see cref="SqlDeleteExpression"/>.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="where">The WHERE filter expression.</param>
    /// <param name="text">The raw statement text.</param>
    /// <param name="location">The source location.</param>
    /// <param name="returning">The written-row projection, if specified.</param>
    /// <param name="sources">The USING sources, if specified.</param>
    internal SqlDeleteExpression(
        SqlTableReference table,
        SqlExpression? where,
        string? text,
        Location? location,
        SqlSyntaxList<SqlSelectColumn>? returning = null,
        SqlSyntaxList<SqlFromItem>? sources = null)
        : base(SqlQueryCommandType.Delete, text, location)
    {
        Table = table;
        _using = sources ?? [];
        _returning = returning;
        Where = where;
    }

    /// <summary>
    /// Gets the target table reference.
    /// </summary>
    public SqlTableReference Table { get; }

    /// <summary>Gets the comma-separated USING sources and their join trees; empty when absent.</summary>
    public IReadOnlyList<SqlFromItem> Using => _using;

    /// <summary>Gets the written-row projection, or null when RETURNING is absent.</summary>
    public IReadOnlyList<SqlSelectColumn>? Returning => _returning;

    /// <summary>
    /// Gets the WHERE filter expression, if present.
    /// </summary>
    public SqlExpression? Where { get; }
}
