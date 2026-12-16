using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A JSON_TABLE row pattern with its direct columns and ordered NESTED paths.
/// The output lists direct columns first, then each nested subtree.
/// </summary>
public sealed class SqlJsonTablePath
{
    internal SqlJsonTablePath(string? name, SqlJsonFunctionExpression query,
        IReadOnlyList<(string Name, SqlJsonFunctionExpression? Expression)> columns,
        IReadOnlyList<SqlJsonTablePath> nested)
    {
        Name = name;
        Query = query;
        Columns = columns;
        Nested = nested;
    }

    /// <summary>
    /// Gets the optional name following the row path.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// Gets the sequence selector. The root owns the context, PASSING arguments and table
    /// error policy. Nested selectors use the parent item in place of the NULL placeholder.
    /// </summary>
    public SqlJsonFunctionExpression Query { get; }

    /// <summary>
    /// Gets the named column expressions. A null expression denotes FOR ORDINALITY.
    /// Each expression uses the row item in place of its NULL context placeholder.
    /// </summary>
    public IReadOnlyList<(string Name, SqlJsonFunctionExpression? Expression)> Columns { get; }

    /// <summary>
    /// Gets the sibling row patterns in declaration order.
    /// </summary>
    public IReadOnlyList<SqlJsonTablePath> Nested { get; }
}
