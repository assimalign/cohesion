using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A parenthesized VALUES row list in a SELECT's FROM or JOIN list.
/// </summary>
public sealed class SqlValuesReference : SqlRelationReference
{
    internal SqlValuesReference(IReadOnlyList<IReadOnlyList<SqlExpression>> rows, bool isLateral,
        string? alias, IReadOnlyList<string> columns)
        : base(alias)
    {
        Rows = rows;
        IsLateral = isLateral;
        Columns = columns;
    }

    /// <summary>
    /// Gets the equally wide rows of expressions in source order.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<SqlExpression>> Rows { get; }

    /// <summary>
    /// Gets whether the expressions may reference preceding FROM inputs.
    /// </summary>
    public bool IsLateral { get; }

    /// <summary>
    /// Gets the optional aliases for the leading output columns.
    /// </summary>
    public IReadOnlyList<string> Columns { get; }
}
