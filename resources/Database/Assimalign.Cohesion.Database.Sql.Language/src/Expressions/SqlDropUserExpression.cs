using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents <c>DROP USER</c> in the current database.
/// </summary>
public sealed class SqlDropUserExpression : SqlQueryExpression
{
    internal SqlDropUserExpression(string name, bool ifExists, Location location)
        : base(SqlQueryCommandType.Drop, null, location)
    {
        Name = name;
        IfExists = ifExists;
    }

    /// <summary>
    /// Gets the database user name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets whether an absent name is accepted.
    /// </summary>
    public bool IfExists { get; }
}
