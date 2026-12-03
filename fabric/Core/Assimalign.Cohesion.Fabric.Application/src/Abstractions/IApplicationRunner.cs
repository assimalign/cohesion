using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Receives a Fabric application's desired state at startup.</summary>
public interface IApplicationRunner
{
    /// <summary>Submits the application's manifest for processing.</summary>
    /// <param name="manifest">The typed application manifest.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing submission.</returns>
    Task RunAsync(ApplicationManifest manifest, CancellationToken cancellationToken = default);
}
