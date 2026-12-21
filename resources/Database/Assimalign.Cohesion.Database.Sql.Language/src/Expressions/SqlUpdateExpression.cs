using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>
/// Represents a parsed UPDATE statement.
/// </summary>
public sealed class SqlUpdateExpression : SqlQueryExpression
{
    private SqlSyntaxList<SqlCommonTableExpression> _commonTables = [];
    private readonly SqlSyntaxList<SqlFromItem> _from;
    private readonly SqlSyntaxList<SqlSelectColumn>? _returning;
    private readonly SqlSyntaxList<SqlAssignment> _assignments;

    /// <summary>Gets the statement's WITH definitions, in declaration order.</summary>
    public IReadOnlyList<SqlCommonTableExpression> CommonTables => _commonTables;

    internal void SetCommonTables(SqlSyntaxList<SqlCommonTableExpression> definitions) => _commonTables = definitions;

    /// <summary>
    /// Initializes a new <see cref="SqlUpdateExpression"/>.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="assignments">The SET assignments.</param>
    /// <param name="where">The WHERE filter expression.</param>
    /// <param name="text">The raw statement text.</param>
    /// <param name="location">The source location.</param>
    /// <param name="returning">The written-row projection, if specified.</param>
    /// <param name="sources">The FROM sources, if specified.</param>
    internal SqlUpdateExpression(
        SqlTableReference table,
        SqlSyntaxList<SqlAssignment> assignments,
        SqlExpression? where,
        string? text,
        Location? location,
        SqlSyntaxList<SqlSelectColumn>? returning = null,
        SqlSyntaxList<SqlFromItem>? sources = null)
        : base(SqlQueryCommandType.Update, text, location)
    {
        Table = table;
        _from = sources ?? [];
        _returning = returning;
        _assignments = assignments;
        Where = where;
    }

    /// <summary>
    /// Gets the target table reference.
    /// </summary>
    public SqlTableReference Table { get; }

    /// <summary>Gets the comma-separated FROM sources and their join trees; empty when absent.</summary>
    public IReadOnlyList<SqlFromItem> From => _from;

    /// <summary>Gets the written-row projection, or null when RETURNING is absent.</summary>
    public IReadOnlyList<SqlSelectColumn>? Returning => _returning;

    /// <summary>
    /// Gets the SET assignments.
    /// </summary>
    public IReadOnlyList<SqlAssignment> Assignments => _assignments;

    /// <summary>
    /// Gets the WHERE filter expression, if present.
    /// </summary>
    public SqlExpression? Where { get; }
}
