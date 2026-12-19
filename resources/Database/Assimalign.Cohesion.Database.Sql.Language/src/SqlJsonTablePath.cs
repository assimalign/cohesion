using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A JSON_TABLE row pattern with its direct columns and ordered NESTED paths.
/// The output lists direct columns first, then each nested subtree.
/// </summary>
public sealed class SqlJsonTablePath
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<(string Name, SqlJsonFunctionExpression? Expression)> _columns;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlJsonTablePath> _nested;

    internal SqlJsonTablePath(string? name, SqlJsonFunctionExpression query,
        SqlSyntaxList<(string Name, SqlJsonFunctionExpression? Expression)> columns,
        SqlSyntaxList<SqlJsonTablePath> nested)
    {
        Name = name;
        Query = query;
        _columns = columns;
        _nested = nested;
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
    public IReadOnlyList<(string Name, SqlJsonFunctionExpression? Expression)> Columns => _columns;

    /// <summary>
    /// Gets the sibling row patterns in declaration order.
    /// </summary>
    public IReadOnlyList<SqlJsonTablePath> Nested => _nested;
}
