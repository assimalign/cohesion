using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Stores each application's deployed state. Internal until the public store seam is designed.
/// </summary>
internal interface IResourceManagerStateStore
{
    /// <summary>
    /// Lists the applications that have a stored deployment, with their current revisions.
    /// </summary>
    ValueTask<IReadOnlyList<ResourceApplicationSummary>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the application's stored state, or <see langword="null"/> when it was never deployed.
    /// </summary>
    ValueTask<ResourceManagerApplicationSnapshot?> GetAsync(ApplicationId application, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the application's stored state.
    /// </summary>
    ValueTask SaveAsync(ApplicationId application, ResourceManagerApplicationSnapshot snapshot, CancellationToken cancellationToken = default);
}
