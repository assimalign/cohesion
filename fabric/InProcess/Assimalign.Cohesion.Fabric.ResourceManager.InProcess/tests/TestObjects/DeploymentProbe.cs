using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Tests.TestObjects;

internal sealed class DeploymentProbe : Resource, IResourceManagerProvider
{
    private readonly ResourceOutputReference? _output;

    internal DeploymentProbe(ResourceName name) : base(name, new("tests", "deploymentProbe")) { }

    internal DeploymentProbe(ApplicationId application, ResourceId web) : base("deployment-probe", new("tests", "deploymentProbe"))
    {
        _output = new ResourceOutputReference(new ResourceAddress(application, web), "url");
    }

    public ResourceCategory Category => Id.Category;

    internal string? Url { get; private set; }

    public Task<ProviderResourcePlan> PlanAsync(Resource resource, CancellationToken cancellationToken = default)
        => Task.FromResult(new ProviderResourcePlan());

    public ValueTask<ProviderResourceReconcileResult> ReconcileAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
    {
        Url = context.Outputs.GetValueOrDefault(_output!);
        return ValueTask.FromResult(new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Ready });
    }

    public ValueTask<bool> ReleaseAsync(ProviderResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(true);
}
