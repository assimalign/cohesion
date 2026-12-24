namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Determines how an engine build provisions a declared graph database.
/// </summary>
public enum GraphProvisioningMode : byte
{
    /// <summary>
    /// Create the database if missing and run the supplied statements.
    /// </summary>
    Apply = 0,

    /// <summary>
    /// Require an existing database and an empty list from every callback.
    /// </summary>
    Verify = 1,
}
