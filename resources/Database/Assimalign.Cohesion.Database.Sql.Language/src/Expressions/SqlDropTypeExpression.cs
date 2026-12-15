using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents a parsed DROP TYPE statement.
/// </summary>
public sealed class SqlDropTypeExpression : SqlQueryExpression
{
    internal SqlDropTypeExpression(List<string> names, bool ifExists, Location location)
        : base(SqlQueryCommandType.Drop, null, location)
    {
        Names = names.AsReadOnly();
        IfExists = ifExists;
    }

    /// <summary>
    /// Gets the type names.
    /// </summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>
    /// Gets the flag allowing missing types.
    /// </summary>
    public bool IfExists { get; }
}
