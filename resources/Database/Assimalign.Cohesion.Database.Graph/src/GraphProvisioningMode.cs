namespace Assimalign.Cohesion.Database.Graph;

/// <summary>
/// Determines how an engine build provisions a declared graph database.
/// </summary>
public enum GraphProvisioningMode : byte
{
    /// <summary>
    /// Create the database if missing, store the declared principals and run pending named scripts
    /// and callback statements.
    /// </summary>
    Apply = 0,

    /// <summary>
    /// Require an existing database, each declared principal stored as it is declared, a matching
    /// record for each named script and an empty list from every callback.
    /// </summary>
    Verify = 1,
}
