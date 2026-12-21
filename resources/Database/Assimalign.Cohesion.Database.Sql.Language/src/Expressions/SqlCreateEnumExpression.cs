using System.Collections.Generic;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents a parsed CREATE TYPE statement.
/// </summary>
public sealed class SqlCreateEnumExpression : SqlQueryExpression
{
    private readonly SqlSyntaxList<string> _labels;

    internal SqlCreateEnumExpression(string name, SqlSyntaxList<string> labels, Location location)
        : base(SqlQueryCommandType.Create, null, location)
    {
        Name = name;
        _labels = labels;
    }

    /// <summary>
    /// Gets the type name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the labels in declaration order.
    /// </summary>
    public IReadOnlyList<string> Labels => _labels;
}
