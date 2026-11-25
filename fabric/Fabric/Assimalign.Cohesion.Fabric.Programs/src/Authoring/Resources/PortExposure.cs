namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies when a port can participate in an exposure.
/// </summary>
public enum PortExposure
{
    /// <summary>
    /// Includes the port when an exposure leaves its port list unspecified.
    /// </summary>
    ByDefault,
    /// <summary>
    /// Includes the port only when named by the exposure.
    /// </summary>
    WhenNamed,
    /// <summary>
    /// Keeps the port unavailable for exposure.
    /// </summary>
    Never,
}
