using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents a parsed CREATE TYPE statement.
/// </summary>
public sealed class SqlCreateEnumExpression : SqlQueryExpression
{
    internal SqlCreateEnumExpression(string name, List<string> labels, Location location)
        : base(SqlQueryCommandType.Create, null, location)
    {
        Name = name;
        Labels = labels.AsReadOnly();
    }

    /// <summary>
    /// Gets the type name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the labels in declaration order.
    /// </summary>
    public IReadOnlyList<string> Labels { get; }
}
