using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// A resource manager: the process that deploys application resource models to one platform.
/// </summary>
public interface IResourceManager
{
    /// <summary>
    /// Gets the state shared by the running resource manager.
    /// </summary>
    IResourceManagerContext Context { get; }

    /// <summary>
    /// Starts the resource manager.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the start.</param>
    /// <returns>A task that completes when the resource manager has started.</returns>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the resource manager.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the stop.</param>
    /// <returns>A task that completes when the resource manager has stopped.</returns>
    Task StopAsync(CancellationToken cancellationToken = default);
}
