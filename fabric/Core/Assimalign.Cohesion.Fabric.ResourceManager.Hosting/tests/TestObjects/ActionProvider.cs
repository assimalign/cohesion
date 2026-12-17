using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

internal sealed class ActionProvider : IResourceManagerProvider
{
    internal const string Verb = "restart";

    public ResourceCategory Category => TestResource.Owners;

    internal List<ResourceActionContext> Invoked { get; } = [];

    public Task<ProviderResourcePlan> PlanAsync(Resource resource, CancellationToken cancellationToken = default)
        => Task.FromResult(new ProviderResourcePlan());

    public ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Ready });

    public ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);

    internal void Register(IResourceManagerPipelineBuilder pipeline)
        => pipeline.UseApplicationAction(Category, Verb, InvokeAsync).UseTenantAction(Category, Verb, InvokeAsync);

    private Task<ResourceActionResult> InvokeAsync(ResourceActionContext context, CancellationToken cancellationToken = default)
    {
        if (context.Input.ValueKind != JsonValueKind.String)
        {
            return Task.FromResult<ResourceActionResult>(new ResourceActionError("inputInvalid", "A string is required."));
        }
        Invoked.Add(context);
        context.Resource.Metadata["result"] = $"{context.Action} {context.Input.GetString()}";
        return Task.FromResult<ResourceActionResult>(context.Resource);
    }
}
