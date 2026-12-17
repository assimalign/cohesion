
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

using Assimalign.Cohesion.Fabric.Platforms;

/// <summary>
/// Groups the providers supplied by a named deployment platform.
/// </summary>
public interface IResourceManagerPlatform
{
    /// <summary>
    /// Get's the name of the platform.
    /// </summary>
    PlatformName Name { get; }

    /// <summary>
    /// Get's the platform specific providers.
    /// </summary>
    IReadOnlyList<IResourceManagerProvider> Providers { get; }
}
