using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;

internal sealed class DeploymentProbe : Resource, IResourceManagerProvider
{
    private readonly ResourceOutputReference _output;

    internal DeploymentProbe(ApplicationId application, ResourceId web)
    {
        _output = new ResourceOutputReference(application.Tenant.Name, application.Name, web, "url");
    }

    public override ResourceName Name => "deployment-probe";

    public override ResourceCategory Category => new("tests", "deploymentProbe");

    internal string? Url { get; private set; }

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
        => Task.FromResult(new ResourcePlan());

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        Url = context.Outputs.GetValueOrDefault(_output);
        return ValueTask.FromResult(new ResourceReconcileResult { State = ResourceReconcileState.Ready });
    }

    public ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);
}
