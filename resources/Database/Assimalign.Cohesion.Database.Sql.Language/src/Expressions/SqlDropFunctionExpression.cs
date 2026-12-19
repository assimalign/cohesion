using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>Represents a parsed function DROP statement.</summary>
public sealed class SqlDropFunctionExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<string> _parameterTypes;

    internal SqlDropFunctionExpression(string name, SqlSyntaxList<string> parameterTypes, Location location)
        : base(SqlQueryCommandType.Drop, null, location)
    {
        Name = name;
        _parameterTypes = parameterTypes;
    }

    /// <summary>Gets the function name.</summary>
    public string Name { get; }

    /// <summary>Gets the ordered parameter types.</summary>
    public IReadOnlyList<string> ParameterTypes => _parameterTypes;
}
