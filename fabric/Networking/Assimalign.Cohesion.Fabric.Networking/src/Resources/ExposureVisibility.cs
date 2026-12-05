namespace Assimalign.Cohesion.Fabric.Networking;

/// <summary>
/// Who may reach an exposed port.
/// </summary>
public enum ExposureVisibility
{
    /// <summary>
    /// Other resources in the same environment.
    /// </summary>
    Internal,

    /// <summary>
    /// Clients outside the environment.
    /// </summary>
    Public,
}
