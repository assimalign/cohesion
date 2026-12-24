namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Determines how an engine build provisions a declared graph database.
/// </summary>
public enum GraphProvisioningMode : byte
{
    /// <summary>
    /// Create the database if missing and run pending named scripts and callback statements.
    /// </summary>
    Apply = 0,

    /// <summary>
    /// Require an existing database, a matching record for each named script and an empty list from every callback.
    /// </summary>
    Verify = 1,
}
