using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;

/// <summary>
/// A provider for one category that records each call and the context it reconciled.
/// </summary>
internal sealed class RecordingProvider : IResourceManagerProvider
{
    private readonly List<string> _log;

    internal RecordingProvider(ResourceCategory category, List<string> log)
    {
        Category = category;
        _log = log;
    }

    public ResourceCategory Category { get; }

    internal Func<ResourceOperationContext, ResourceReconcileResult> Reconcile { get; init; } =
        static _ => new ResourceReconcileResult { State = ResourceReconcileState.Ready };

    internal List<ResourceOperationContext> Reconciled { get; } = [];

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        _log.Add($"plan {resource.Id}");
        return Task.FromResult(new ResourcePlan());
    }

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        _log.Add($"reconcile {context.Resource.Id}");
        Reconciled.Add(context);
        return ValueTask.FromResult(Reconcile(context));
    }

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        _log.Add($"release {context.Resource.Id}");
        return ValueTask.FromResult(true);
    }
}
