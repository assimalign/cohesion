namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The state shared by a running resource manager.
/// </summary>
public interface IResourceManagerContext
{
    /// <summary>
    /// Gets the platform the resource manager deploys to.
    /// </summary>
    IResourceManagerPlatform Platform { get; }
}
