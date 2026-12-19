using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

using Assimalign.Cohesion.Database.Language;

/// <summary>
/// Represents a B-tree, full-text or spatial CREATE INDEX statement.
/// </summary>
public sealed class SqlCreateIndexExpression : SqlQueryExpression
{
    /// <summary>
    /// Initializes a new <see cref="SqlCreateIndexExpression"/>.
    /// </summary>
    /// <param name="indexName">The name of the index being created.</param>
    /// <param name="table">The table the index is created on.</param>
    /// <param name="keyOrders">Effective per-column directions and NULL placement.</param>
    /// <param name="columns">The ordered key column names.</param>
    /// <param name="includedColumns">Column names stored in the leaf payload, in declaration order.</param>
    /// <param name="isUnique">Whether UNIQUE was specified.</param>
    /// <param name="ifNotExists">Whether IF NOT EXISTS was specified.</param>
    /// <param name="predicate">The optional row-local index predicate.</param>
    /// <param name="text">The raw statement text.</param>
    /// <param name="location">The source location.</param>
    internal SqlCreateIndexExpression(
        string indexName,
        SqlTableReference table,
        IReadOnlyList<string> columns,
        IReadOnlyList<SqlIndexKeyOrder> keyOrders,
        IReadOnlyList<string> includedColumns,
        bool isUnique,
        bool ifNotExists,
        SqlExpression? predicate,
        string? text,
        Location? location)
        : base(SqlQueryCommandType.Create, text, location)
    {
        IndexName = indexName;
        Table = table;
        Columns = columns;
        KeyOrders = keyOrders;
        IncludedColumns = includedColumns;
        IsUnique = isUnique;
        IfNotExists = ifNotExists;
        Predicate = predicate;
    }

    /// <summary>
    /// Gets the name of the index being created.
    /// </summary>
    public string IndexName { get; }

    /// <summary>
    /// Gets the table the index is created on.
    /// </summary>
    public SqlTableReference Table { get; }

    /// <summary>
    /// Gets the ordered key column names.
    /// </summary>
    public IReadOnlyList<string> Columns { get; }

    /// <summary>Gets the non-key columns stored in each leaf entry, in declaration order.</summary>
    public IReadOnlyList<string> IncludedColumns { get; }

    /// <summary>Gets the effective order of each key column.</summary>
    public IReadOnlyList<SqlIndexKeyOrder> KeyOrders { get; }

    /// <summary>
    /// Gets whether the index enforces key uniqueness.
    /// </summary>
    public bool IsUnique { get; }

    /// <summary>
    /// Gets whether IF NOT EXISTS was specified.
    /// </summary>
    public bool IfNotExists { get; }

    /// <summary>Gets the optional predicate; only rows for which it is TRUE are indexed.</summary>
    public SqlExpression? Predicate { get; }

    /// <summary>
    /// Gets the index access method. An omitted USING clause selects a B-tree.
    /// </summary>
    public SqlIndexMethod Method { get; internal init; }

    /// <summary>
    /// Gets the explicit planar bounds, or null when WITH was omitted.
    /// </summary>
    public SqlSpatialExtent? SpatialExtent { get; internal init; }

    /// <summary>
    /// Gets the FULLTEXT configuration, including its default, or null for other methods.
    /// </summary>
    public string? FullTextConfig { get; internal init; }
}
