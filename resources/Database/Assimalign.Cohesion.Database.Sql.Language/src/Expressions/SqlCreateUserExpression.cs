using System.Diagnostics;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// A database role named in a SQL user statement.
/// </summary>
public enum SqlUserRole
{
    /// <summary>
    /// Reads data.
    /// </summary>
    Reader,
    /// <summary>
    /// Reads and writes data.
    /// </summary>
    Writer,
    /// <summary>
    /// Has all rights in the database.
    /// </summary>
    Owner,
}

/// <summary>
/// Represents <c>CREATE USER</c> in the current database.
/// </summary>
public sealed class SqlCreateUserExpression : SqlQueryExpression
{
    internal SqlCreateUserExpression(string name, bool ifNotExists, string? password,
        string? passwordParameter, string? issuer, string? subject, string? group,
        SqlUserRole role, Location location)
        : base(SqlQueryCommandType.Create, null, location)
    {
        Name = name;
        IfNotExists = ifNotExists;
        Password = password;
        PasswordParameter = passwordParameter;
        Issuer = issuer;
        Subject = subject;
        Group = group;
        Role = role;
    }

    /// <summary>
    /// Gets the database user name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets whether an existing name is accepted.
    /// </summary>
    public bool IfNotExists { get; }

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
    /// Gets the external issuer, or null for password login.
    /// </summary>
    public string? Issuer { get; }

    /// <summary>
    /// Gets the external subject, or null.
    /// </summary>
    public string? Subject { get; }

    /// <summary>
    /// Gets the external group, or null.
    /// </summary>
    public string? Group { get; }

    /// <summary>
    /// Gets the role of the user.
    /// </summary>
    public SqlUserRole Role { get; }
}
