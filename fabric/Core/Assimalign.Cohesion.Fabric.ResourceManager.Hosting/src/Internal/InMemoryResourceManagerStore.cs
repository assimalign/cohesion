using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class InMemoryResourceManagerStore : IResourceManagerStore
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<ResourceScope, SemaphoreSlim> _writers = new();
    private readonly Dictionary<ResourceScope, long> _lastRevisions = [];
    private readonly Dictionary<ResourceScope, ResourceManagerSnapshot> _snapshots = [];

    public ValueTask<IAsyncDisposable> AcquireWriterAsync(ResourceScope scope, CancellationToken cancellationToken = default)
        => ScopeWriter.AcquireAsync(_writers.GetOrAdd(scope, static _ => new SemaphoreSlim(1, 1)), null, cancellationToken);

    public ValueTask<long> GetLastRevisionAsync(ResourceScope scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_lastRevisions.GetValueOrDefault(scope));
        }
    }

    public ValueTask<ResourceManagerSnapshot?> GetAsync(ResourceScope scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_snapshots.GetValueOrDefault(scope));
        }
    }

    public ValueTask<IReadOnlyList<ResourceManagerSnapshot>> ListAsync(TenantId tenant, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<ResourceManagerSnapshot>>(
                _snapshots.Values.Where(snapshot => ResourceManagerOperations.TenantOf(snapshot.Scope) == tenant).ToArray());
        }
    }

    public ValueTask<bool> TryCommitAsync(ResourceManagerSnapshot snapshot, long expectedRevision, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var current = _snapshots.GetValueOrDefault(snapshot.Scope);
            if ((current?.Revision ?? 0) != expectedRevision)
            {
                return ValueTask.FromResult(false);
            }
            if (current is not null && snapshot.Revision == expectedRevision)
            {
                _snapshots[snapshot.Scope] = current with { PendingReleases = snapshot.PendingReleases };
                return ValueTask.FromResult(true);
            }
            if (snapshot.Revision != checked(_lastRevisions.GetValueOrDefault(snapshot.Scope) + 1))
            {
                return ValueTask.FromResult(false);
            }
            _snapshots[snapshot.Scope] = snapshot;
            _lastRevisions[snapshot.Scope] = snapshot.Revision;
            return ValueTask.FromResult(true);
        }
    }

    public ValueTask<bool> TryDeleteAsync(ResourceScope scope, long expectedRevision, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_snapshots.GetValueOrDefault(scope)?.Revision == expectedRevision && _snapshots.Remove(scope));
        }
    }
}
