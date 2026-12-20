using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents a parsed DROP TYPE statement.
/// </summary>
public sealed class SqlDropTypeExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<string> _names;

    internal SqlDropTypeExpression(SqlSyntaxList<string> names, bool ifExists, Location location)
        : base(SqlQueryCommandType.Drop, null, location)
    {
        _names = names;
        IfExists = ifExists;
    }

    /// <summary>
    /// Gets the type names.
    /// </summary>
    public IReadOnlyList<string> Names => _names;

    /// <summary>
    /// Gets the flag allowing missing types.
    /// </summary>
    public bool IfExists { get; }
}
