using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Keeps each application's deployed state in memory for the life of the resource manager.
/// </summary>
internal sealed class InMemoryResourceManagerStateStore : IResourceManagerStateStore
{
    private readonly ConcurrentDictionary<ApplicationId, ResourceManagerApplicationSnapshot> _snapshots = new();

    public ValueTask<ResourceManagerApplicationSnapshot?> GetAsync(ApplicationId application, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_snapshots.TryGetValue(application, out var snapshot) ? snapshot : null);
    }

    public ValueTask SaveAsync(ApplicationId application, ResourceManagerApplicationSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _snapshots[application] = snapshot;
        return ValueTask.CompletedTask;
    }
}
