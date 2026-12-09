using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

/// <summary>
/// Verifies that a deploy applies the portable resources and the resources of the resource manager's own platform.
/// </summary>
public sealed class ResourceManagerPlatformTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply a resource of its own platform, whatever the case of the name")]
    public async Task DeployAsync_WithResourceOfItsPlatform_ShouldApplyIt()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestPlatformResource("ingress", "Test"))
            .Build();

        // Act
        var result = await manager.DeployAsync(model);

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        log.ShouldBe(["plan ingress", "reconcile ingress"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should drop a resource of another platform without a diagnostic")]
    public async Task DeployAsync_WithResourceOfAnotherPlatform_ShouldDropItWithoutDiagnostic()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestResource("api"))
            .AddResource(new TestPlatformResource("ingress", "other"))
            .Build();

        // Act
        var result = await manager.DeployAsync(model);

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        log.ShouldBe(["plan api", "reconcile api"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should stop before anything is applied when a kept resource requires a resource of another platform")]
    public async Task DeployAsync_WithPrerequisiteOnAnotherPlatform_ShouldStopBeforeAnythingIsApplied()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var ingress = new TestPlatformResource("ingress", "other");
        var api = new TestResource("api");
        var model = new ResourceModelBuilder(_application)
            .AddResource(ingress)
            .AddResource(context =>
            {
                context.Require(ingress.Id);
                return api;
            })
            .Build();

        // Act
        var exception = await Should.ThrowAsync<ArgumentException>(async () => await manager.DeployAsync(model));

        // Assert
        exception.Message.ShouldContain(api.Id.Value, Case.Sensitive);
        exception.Message.ShouldContain(ingress.Id.Value, Case.Sensitive);
        log.ShouldBeEmpty();
    }

    private static ResourceManagerHost Build(params IResourceManagerProvider[] providers)
        => ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(providers)).Build();
}
