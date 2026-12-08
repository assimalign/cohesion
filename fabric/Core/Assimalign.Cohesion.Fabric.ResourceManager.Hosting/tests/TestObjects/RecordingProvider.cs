using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class RecordingProvider : IResourceManagerProvider
{
    private readonly List<string> _log;

    internal RecordingProvider(ResourceCategory category, List<string> log)
    {
        Category = category;
        _log = log;
    }

    public ResourceCategory Category { get; }

    internal Func<IResource, ResourcePlan> Plan { get; init; } = static _ => new ResourcePlan();

    internal Func<ResourceOperationContext, ResourceReconcileResult> Reconcile { get; init; } =
        static _ => new ResourceReconcileResult { State = ResourceReconcileState.Ready };

    internal Func<ResourceOperationContext, bool> Release { get; init; } = static _ => true;

    internal List<ResourceOperationContext> Reconciled { get; } = [];

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        _log.Add($"plan {resource.Name}");
        return Task.FromResult(Plan(resource));
    }

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        _log.Add($"reconcile {context.Resource.Name}");
        Reconciled.Add(context);
        return ValueTask.FromResult(Reconcile(context));
    }

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        _log.Add($"release {context.Resource.Name}");
        return ValueTask.FromResult(Release(context));
    }
}
