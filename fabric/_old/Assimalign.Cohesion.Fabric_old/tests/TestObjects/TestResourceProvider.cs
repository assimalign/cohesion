using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceModel.Tests.TestObjects;

internal sealed class TestResourceProvider : IFabricResourceProvider
{
    public TestResourceProvider(string type)
    {
        Manifest = new ResourceProviderManifest(
            [new ResourceTypeManifest(new ResourceTypeName(type), [new PlatformApiVersion("2026-12-01")], [])],
            []);
    }

    public ResourceProviderManifest Manifest { get; }

    public FabricDiagnostics Validate(ResourceView resource, ResourceValidationContext context) => FabricDiagnostics.None;

    public ResourcePlan Plan(ResourceView resource, FabricEnvironment environment) => ResourcePlan.Empty;

    public ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ResourceReconcileResult(ProvisioningState.Succeeded, [], new Dictionary<string, JsonElement>(), [], [], null));

    public ValueTask<ResourceReleaseResult> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ResourceReleaseResult(true, []));

    public ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ResourceActionResult(true, new Dictionary<string, JsonElement>(), []));
}
