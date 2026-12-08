using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Platforms;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A platform the resource manager deploys to, with the providers it brings.
/// </summary>
public interface IResourceManagerPlatform
{
    /// <summary>
    /// Gets the platform's name, used to select platform resources from a model.
    /// </summary>
    PlatformName Name { get; }

    /// <summary>
    /// Gets the providers the platform brings.
    /// </summary>
    IReadOnlyList<IResourceManagerProvider> Providers { get; }
}
