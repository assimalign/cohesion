using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

public interface IResourceManagerApplicationContext
{
    /// <summary>
    /// 
    /// </summary>
    IResourceManagerPipeline Pipeline { get; }

    /// <summary>
    /// 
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
