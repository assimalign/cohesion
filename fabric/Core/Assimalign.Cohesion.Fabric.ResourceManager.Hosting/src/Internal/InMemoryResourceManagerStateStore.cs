using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

/// <summary>
/// Keeps each application's deployed state in memory for the life of the resource manager.
/// </summary>
internal sealed class InMemoryResourceManagerStateStore : IResourceManagerStateStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<ApplicationId, ResourceManagerApplicationSnapshot> _snapshots = [];
    private readonly List<ApplicationId> _order = [];

    public ValueTask<IReadOnlyList<ResourceApplicationSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var summaries = new ResourceApplicationSummary[_order.Count];
            for (var index = 0; index < summaries.Length; index++)
            {
                var application = _order[index];
                summaries[index] = new ResourceApplicationSummary(application, _snapshots[application].Revision);
            }
            return ValueTask.FromResult<IReadOnlyList<ResourceApplicationSummary>>(summaries);
        }
    }

    public ValueTask<ResourceManagerApplicationSnapshot?> GetAsync(ApplicationId application, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_snapshots.GetValueOrDefault(application));
        }
    }

    public ValueTask SaveAsync(ApplicationId application, ResourceManagerApplicationSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_snapshots.ContainsKey(application))
            {
                _order.Add(application);
            }
            _snapshots[application] = snapshot;
        }
        return ValueTask.CompletedTask;
    }
}
