using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Runs the command selected for a built fabric application.
/// </summary>
public interface IApplication : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets the context of the built application.
    /// </summary>
    IApplicationContext Context { get; }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task StopAsync(CancellationToken cancellationToken = default);
}
