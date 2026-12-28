using System.Diagnostics;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents <c>ALTER USER</c> in the current database.
/// </summary>
public sealed class SqlAlterUserExpression : SqlQueryExpression
{
    internal SqlAlterUserExpression(string name, string? password,
        string? passwordParameter, SqlUserRole? role, Location location)
        : base(SqlQueryCommandType.Alter, null, location)
    {
        Name = name;
        Password = password;
        PasswordParameter = passwordParameter;
        Role = role;
    }

    /// <summary>
    /// Gets the database user name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the password literal, or null for a parameter or no password clause.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password { get; }

    /// <summary>
    /// Gets the password parameter including its sigil, or null.
    /// </summary>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? PasswordParameter { get; }

    /// <summary>
    /// Gets the new role, or null to keep the current one.
    /// </summary>
    public SqlUserRole? Role { get; }
}
