using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A parenthesized VALUES row list in a SELECT's FROM or JOIN list.
/// </summary>
public sealed class SqlValuesReference : SqlRelationReference
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<SqlSyntaxList<SqlExpression>> _rows;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly SqlSyntaxList<string> _columns;

    internal SqlValuesReference(SqlSyntaxList<SqlSyntaxList<SqlExpression>> rows, bool isLateral,
        string? alias, SqlSyntaxList<string> columns)
        : base(alias)
    {
        _rows = rows;
        IsLateral = isLateral;
        _columns = columns;
    }

    /// <summary>
    /// Gets the equally wide rows of expressions in source order.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<SqlExpression>> Rows => _rows;

    /// <summary>
    /// Gets whether the expressions may reference preceding FROM inputs.
    /// </summary>
    public bool IsLateral { get; }

    /// <summary>
    /// Gets the optional aliases for the leading output columns.
    /// </summary>
    public IReadOnlyList<string> Columns => _columns;
}
