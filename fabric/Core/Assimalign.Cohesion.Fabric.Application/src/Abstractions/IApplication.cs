using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// A built Fabric application and its local hosting lifecycle.
/// </summary>
public interface IApplication : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets the context of the built application.
    /// </summary>
    IApplicationContext Context { get; }

    /// <summary>
    /// Starts the application and passes its desired state to the configured runner.
    /// </summary>
    /// <param name="cancellationToken">Cancels startup.</param>
    /// <returns>A task representing startup.</returns>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops the local application.
    /// </summary>
    /// <param name="cancellationToken">Cancels shutdown.</param>
    /// <returns>A task representing shutdown.</returns>
    Task StopAsync(CancellationToken cancellationToken = default);
}
