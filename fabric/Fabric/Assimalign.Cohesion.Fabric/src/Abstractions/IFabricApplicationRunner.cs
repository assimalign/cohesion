using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Runs an application an AppHost declared: locally, as an emitted document, as a what-if, or as a deploy.
/// </summary>
/// <remarks>
/// The fabric root declares this seam and does not implement it beyond printing what was declared; the application
/// SDK implements it and registers it once through <see cref="FabricApplicationRunner.Register"/>. The root may not
/// reference the embedded ResourceManager, so the runner lives outside it.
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
