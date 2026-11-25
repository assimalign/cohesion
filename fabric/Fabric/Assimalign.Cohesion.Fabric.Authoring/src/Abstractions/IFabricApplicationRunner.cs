using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.Authoring;

/// <summary>
/// Runs an application an AppHost declared: locally, as an emitted document, as a what-if, or as a deploy.
/// </summary>
/// <remarks>
/// Register a runner in the application builder's services. The hosting project prints a declaration
/// summary when no runner is registered.
/// </remarks>
public interface IFabricApplicationRunner
{
    /// <summary>
    /// Runs the command the AppHost was started with.
    /// </summary>
    /// <param name="application">The validated application: its name, platforms, command and declared resources.</param>
    /// <param name="cancellationToken">A token that cancels the run.</param>
    /// <returns>A task that yields the process exit code.</returns>
    Task<int> RunAsync(FabricApplicationDefinition application, CancellationToken cancellationToken = default);
}
