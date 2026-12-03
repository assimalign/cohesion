using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceModel.Tests;

/// <summary>
/// Verifies provider hooks through the resource provider interface.
/// </summary>
public class FabricResourceProviderTests
{
    /// <summary>
    /// Checks that the base forwards all interface members to a derived provider.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Fabric] - FabricResourceProvider: Should forward interface calls to the derived provider")]
    public async Task InterfaceCalls_DerivedProvider_ShouldReachProviderHooks()
    {
        // Arrange
        var type = new ResourceTypeName("Test.Core/manifests");
        var version = new PlatformApiVersion("2026-12-01");
        var manifest = new ResourceProviderManifest([new ResourceTypeManifest(type, [version], [])], []);
        IFabricResourceProvider provider = new MinimalProvider(manifest);
        var resource = new ResourceView(default, default, type, version, 1, null, default);
        var environment = new FabricEnvironment(default, new PlatformName("test"), version, new FabricEnvironmentPolicy(), new Dictionary<string, string>());
        var operation = new FabricOperation(default, resource.Generation, DateTimeOffset.UnixEpoch);
        var validation = new ResourceValidationContext([environment.Platform], environment);
        var context = new ResourceOperationContext(resource, environment, operation, []);
        var action = new ResourceActionContext(resource, environment, "test", null, operation);

        // Act
        var diagnostics = provider.Validate(resource, validation);
        var plan = provider.Plan(resource, environment);
        var reconcile = await provider.ReconcileAsync(context, CancellationToken.None);
        var release = await provider.ReleaseAsync(context, CancellationToken.None);
        var actionResult = await provider.InvokeActionAsync(action, CancellationToken.None);

        // Assert
        provider.Manifest.ShouldBeSameAs(manifest);
        diagnostics.ShouldBeSameAs(FabricDiagnostics.None);
        plan.ShouldBeSameAs(ResourcePlan.Empty);
        reconcile.State.ShouldBe(ProvisioningState.Succeeded);
        release.Released.ShouldBeTrue();
        actionResult.Succeeded.ShouldBeTrue();
    }

    private sealed class MinimalProvider : FabricResourceProvider
    {
        public MinimalProvider(ResourceProviderManifest manifest)
        {
            Manifest = manifest;
        }

        protected override ResourceProviderManifest Manifest { get; }

        protected override FabricDiagnostics Validate(ResourceView resource, ResourceValidationContext context) => FabricDiagnostics.None;

        protected override ResourcePlan Plan(ResourceView resource, FabricEnvironment environment) => ResourcePlan.Empty;

        protected override ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ResourceReconcileResult(ProvisioningState.Succeeded, [], new Dictionary<string, JsonElement>(), [], [], null));

        protected override ValueTask<ResourceReleaseResult> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ResourceReleaseResult(true, []));

        protected override ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new ResourceActionResult(true, new Dictionary<string, JsonElement>(), []));
    }
}
