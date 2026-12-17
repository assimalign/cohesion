using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Platforms;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class RecordingProvider : IResourceManagerProvider, IResourceManagerPlatform, IAsyncDisposable, IDisposable
{
    private readonly List<string> _log;

    internal RecordingProvider(ResourceCategory category, List<string> log)
    {
        Category = category;
        _log = log;
    }

    public ResourceCategory Category { get; }

    PlatformName IResourceManagerPlatform.Name => "combined";

    IReadOnlyList<IResourceManagerProvider> IResourceManagerPlatform.Providers => [];

    void IDisposable.Dispose() => _log.Add("synchronous disposal");

    internal Func<ValueTask>? Disposing { get; init; }

    public ValueTask DisposeAsync() => Disposing?.Invoke() ?? ValueTask.CompletedTask;

    internal Func<Resource, ProviderResourcePlan> Plan { get; init; } = static _ => new ProviderResourcePlan();

    internal Func<ProviderResourceOperationContext, ProviderResourceReconcileResult> Reconcile { get; init; } =
        static _ => new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Ready };

    internal Func<ProviderResourceOperationContext, bool> Release { get; init; } = static _ => true;

    internal List<ProviderResourceOperationContext> Reconciled { get; } = [];

    public Task<ProviderResourcePlan> PlanAsync(Resource resource, CancellationToken cancellationToken = default)
    {
        _log.Add($"plan {resource.Name}");
        return Task.FromResult(Plan(resource));
    }

    public ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        _log.Add($"reconcile {context.Resource.Name}");
        Reconciled.Add(context);
        return ValueTask.FromResult(Reconcile(context));
    }

    public ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        _log.Add($"release {context.Resource.Name}");
        return ValueTask.FromResult(Release(context));
    }
}
