namespace Assimalign.Cohesion.Database;

/// <summary>
/// Identifies what created a database object, and therefore what is allowed to change it.
/// This separates code-first provisioning from ad-hoc statements: ad-hoc objects remain
/// mutable by ad-hoc statements, while declarations control schema-owned objects.
/// </summary>
public enum DatabaseObjectOwner : byte
{
    /// <summary>Created by a statement or command on a live session. Fully mutable the same way.</summary>
    Adhoc = 0,

    /// <summary>Created through a declaration, such as a SQL script. Only the owner may alter or drop it.</summary>
    Schema = 1,
}
