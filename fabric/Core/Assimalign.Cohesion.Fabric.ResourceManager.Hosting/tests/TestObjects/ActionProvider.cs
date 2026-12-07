using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class ActionProvider : IResourceManagerProvider, IResourceActionProvider
{
    internal const string Verb = "restart";

    public ResourceCategory Category => TestResource.Owners;

    public IReadOnlyList<ResourceActionDefinition> Actions { get; } = [new ResourceActionDefinition(Verb, typeof(string))];

    internal List<ResourceActionContext> Invoked { get; } = [];

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
        => Task.FromResult(new ResourcePlan());

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ResourceReconcileResult { State = ResourceReconcileState.Ready });

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    public ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default)
    {
        Invoked.Add(context);
        return ValueTask.FromResult(new ResourceActionResult($"{context.Request.Action} {context.Request.Input}"));
    }
}
