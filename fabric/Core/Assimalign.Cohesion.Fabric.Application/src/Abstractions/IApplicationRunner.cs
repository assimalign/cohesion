using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Receives a Fabric application's desired state at startup.
/// </summary>
public interface IApplicationRunner
{
    /// <summary>
    /// Submits the application's resource model for processing.
    /// </summary>
    /// <param name="model">The typed application resource model.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing submission.</returns>
    Task RunAsync(IResourceModel model, CancellationToken cancellationToken = default);
}
