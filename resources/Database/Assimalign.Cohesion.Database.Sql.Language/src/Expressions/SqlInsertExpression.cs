using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

/// <summary>
/// Represents a parsed INSERT statement.
/// </summary>
public sealed class SqlInsertExpression : SqlQueryExpression
{
    private SqlSyntaxList<SqlCommonTableExpression> _commonTables = [];
    private readonly SqlSyntaxList<SqlSelectColumn>? _returning;
    private readonly SqlSyntaxList<string>? _columns;
    private readonly SqlSyntaxList<SqlSyntaxList<SqlExpression>>? _values;

    /// <summary>Gets the explicit identity assignment policy.</summary>
    public SqlIdentityOverride Overriding { get; internal set; }

    /// <summary>Gets the statement's WITH definitions, in declaration order.</summary>
    public IReadOnlyList<SqlCommonTableExpression> CommonTables => _commonTables;

    internal void SetCommonTables(SqlSyntaxList<SqlCommonTableExpression> definitions) => _commonTables = definitions;

    /// <summary>
    /// Initializes a new <see cref="SqlInsertExpression"/>.
    /// </summary>
    /// <param name="table">The target table.</param>
    /// <param name="columns">The column list, if specified.</param>
    /// <param name="values">The VALUES rows, if using value lists.</param>
    /// <param name="selectSource">The SELECT source, if using INSERT...SELECT.</param>
    /// <param name="isDefaultValues">Whether the statement inserts one row of defaults.</param>
    /// <param name="text">The raw statement text.</param>
    /// <param name="location">The source location.</param>
    /// <param name="returning">The written-row projection, if specified.</param>
    /// <param name="onConflict">The unique-key conflict action, if specified.</param>
    internal SqlInsertExpression(
        SqlTableReference table,
        SqlSyntaxList<string>? columns,
        SqlSyntaxList<SqlSyntaxList<SqlExpression>>? values,
        SqlQueryBodyExpression? selectSource,
        bool isDefaultValues,
        string? text,
        Location? location,
        SqlSyntaxList<SqlSelectColumn>? returning = null,
        SqlOnConflictClause? onConflict = null)
        : base(SqlQueryCommandType.Insert, text, location)
    {
        Table = table;
        _returning = returning;
        OnConflict = onConflict;
        _columns = columns;
        _values = values;
        SelectSource = selectSource;
        IsDefaultValues = isDefaultValues;
    }

    /// <summary>
    /// Gets the target table reference.
    /// </summary>
    public SqlTableReference Table { get; }

    /// <summary>Gets the written-row projection, or null when RETURNING is absent.</summary>
    public IReadOnlyList<SqlSelectColumn>? Returning => _returning;

    /// <summary>Gets the unique-key conflict action, or null for an ordinary INSERT.</summary>
    public SqlOnConflictClause? OnConflict { get; }

    /// <summary>
    /// Gets the column list, if specified.
    /// </summary>
    public IReadOnlyList<string>? Columns => _columns;

    /// <summary>
    /// Gets the VALUES rows. Each inner list represents one row of values.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<SqlExpression>>? Values => _values;

    /// <summary>
    /// Gets the SELECT source for INSERT...SELECT, if applicable.
    /// </summary>
    public SqlQueryBodyExpression? SelectSource { get; }

    /// <summary>
    /// Gets whether DEFAULT VALUES inserts one row with every column omitted.
    /// </summary>
    /// <remarks>Both <see cref="Values"/> and <see cref="SelectSource"/> are null for this form.</remarks>
    public bool IsDefaultValues { get; }
}
