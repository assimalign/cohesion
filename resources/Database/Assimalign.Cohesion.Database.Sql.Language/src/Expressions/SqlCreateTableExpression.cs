using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>
/// Represents a parsed CREATE TABLE statement.
/// </summary>
public sealed class SqlCreateTableExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<SqlColumnDefinition> _columns;
    private readonly SqlSyntaxList<SqlConstraintDefinition> _constraints;

    /// <summary>
    /// Initializes a new <see cref="SqlCreateTableExpression"/>.
    /// </summary>
    /// <param name="table">The table being created.</param>
    /// <param name="columns">The column definitions.</param>
    /// <param name="ifNotExists">Whether IF NOT EXISTS was specified.</param>
    /// <param name="text">The raw statement text.</param>
    /// <param name="location">The source location.</param>
    internal SqlCreateTableExpression(
        SqlTableReference table,
        SqlSyntaxList<SqlColumnDefinition> columns,
        bool ifNotExists,
        string? text,
        Location? location,
        SqlSyntaxList<SqlConstraintDefinition>? constraints = null)
        : base(SqlQueryCommandType.Create, text, location)
    {
        Table = table;
        _columns = columns;
        IfNotExists = ifNotExists;
        _constraints = constraints ?? [];
    }

    /// <summary>
    /// Gets the table being created.
    /// </summary>
    public SqlTableReference Table { get; }

    /// <summary>
    /// Gets the column definitions.
    /// </summary>
    public IReadOnlyList<SqlColumnDefinition> Columns => _columns;

    /// <summary>
    /// Gets whether IF NOT EXISTS was specified.
    /// </summary>
    public bool IfNotExists { get; }

    /// <summary>Gets all normalized column and table constraints.</summary>
    public IReadOnlyList<SqlConstraintDefinition> Constraints => _constraints;
}
