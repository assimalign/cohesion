using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Hosting;

/// <summary>
/// An application host.
/// </summary>
public interface IHost : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// A unique identifier for the host.
    /// </summary>
    HostId Id { get; }

    /// <summary>
    /// Gets the Host Context.
    /// </summary>
    IHostContext Context { get; }

    /// <summary>
    /// Starts the host. Returns immediately if it is starting or already started.
    /// </summary>
    /// <param name="cancellationToken">Cancels startup. A token cancelled at entry leaves the host unchanged.</param>
    /// <returns>A task that completes after startup or, on failure, after rollback and failure reporting.</returns>
    /// <exception cref="InvalidOperationException">The host is stopping.</exception>
    /// <exception cref="ObjectDisposedException">Disposal has begun.</exception>
    /// <exception cref="OperationCanceledException">Startup was cancelled.</exception>
    /// <exception cref="HostStartupException">The startup time limit expired.</exception>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops a started host. A call in any other state returns immediately, including during startup.
    /// </summary>
    /// <param name="cancellationToken">Requests cancellation of the service drain.</param>
    /// <returns>A task that waits for the stop this call began and reports any stop failure.</returns>
    /// <exception cref="ObjectDisposedException">Disposal has finished.</exception>
    Task StopAsync(CancellationToken cancellationToken = default);
}