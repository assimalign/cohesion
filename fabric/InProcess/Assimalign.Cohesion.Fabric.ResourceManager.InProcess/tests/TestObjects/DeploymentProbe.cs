using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

using Shouldly;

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

    internal async Task<string> DeployUntilReadyAsync(IResourceManagerClient manager, ResourceModel model)
    {
        return (await TestResources.ObserveAsync<string?>(async () =>
        {
            var result = await manager.DeployAsync(model);
            result.Diagnostics.Where(static diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error).ShouldBeEmpty();
            return Url;
        }, static url => url is not null))!;
    }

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
