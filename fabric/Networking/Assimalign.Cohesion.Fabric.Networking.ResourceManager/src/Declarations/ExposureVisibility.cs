namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies who may reach a directly exposed program port.
/// </summary>
public enum ExposureVisibility
{
    /// <summary>
    /// Other resources in the same environment may reach the port.
    /// </summary>
    Internal,

    /// <summary>
    /// Clients outside the environment may reach the port.
    /// </summary>
    Public,
}
