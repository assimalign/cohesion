using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Exposes the installed manager services to factories.
/// </summary>
public interface IResourceManagerApplicationContext
{
    /// <summary>
    /// Gets the pipeline that dispatches resource actions.
    /// </summary>
    IResourceManagerPipeline Pipeline { get; }

    /// <summary>
    /// Gets the store that coordinates writers and retains deployment snapshots.
    /// </summary>
    IResourceManagerStore Store { get; }

    /// <summary>
    /// Get a collection of all the providers registered within the Resource Manager.
    /// </summary>
    IReadOnlyList<IResourceManagerProvider> Providers { get; }

    /// <summary>
    /// Gets a collection of supported platforms.
    /// </summary>
    IReadOnlyList<IResourceManagerPlatform> Platforms { get; }
}
