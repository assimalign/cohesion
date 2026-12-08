namespace Assimalign.Cohesion.Fabric.Platforms;

/// <summary>
/// Declares desired state for a resource owned by a specific platform.
/// </summary>
public interface IPlatformResource : IResource
{
    /// <summary>
    /// Gets the platform that can apply this resource.
    /// </summary>
    PlatformName Platform { get; }
}
