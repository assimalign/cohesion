namespace Assimalign.Cohesion.Database.Security;

/// <summary>
/// The role of a principal in one database. Each role includes the rights of the ones before it.
/// </summary>
/// <remarks>
/// The database decides it. A role claim of the caller's
/// <see cref="System.Security.Claims.ClaimsPrincipal"/> is not one.
/// </remarks>
public enum DatabaseRole
{
    /// <summary>
    /// No role. Every request is refused.
    /// </summary>
    None = 0,

    /// <summary>
    /// Reads data.
    /// </summary>
    Reader,

    /// <summary>
    /// Reads and changes data.
    /// </summary>
    Writer,

    /// <summary>
    /// Has all rights in the database, such as changing its definitions.
    /// </summary>
    Owner,
}
