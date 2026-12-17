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
    private static readonly TenantId _tenant = new("playground");
    private ResourceScope _scope;

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply a resource of its own platform, whatever the case of the name")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithResourceOfItsPlatform_ShouldApplyIt(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Platforms, log));
        var model = new ResourceModelBuilder(_scope)
            .AddResource(new TestPlatformResource("ingress", "Test"))
            .Build();

        // Act
        var result = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        log.ShouldBe(["plan ingress", "reconcile ingress"]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should drop a resource of another platform without a diagnostic")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithResourceOfAnotherPlatform_ShouldDropItWithoutDiagnostic(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log), new RecordingProvider(TestResource.Platforms, log));
        var model = new ResourceModelBuilder(_scope)
            .AddResource(new TestResource("api"))
            .AddResource(new TestPlatformResource("ingress", "other"))
            .Build();

        // Act
        var result = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        log.ShouldBe(["plan api", "reconcile api"]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should stop before anything is applied when a kept resource requires a resource of another platform")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithPrerequisiteOnAnotherPlatform_ShouldStopBeforeAnythingIsApplied(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log), new RecordingProvider(TestResource.Platforms, log));
        var ingress = new TestPlatformResource("ingress", "other");
        var api = new TestResource("api");
        var model = new ResourceModelBuilder(_scope)
            .AddResource(ingress)
            .AddResource(context =>
            {
                context.Require(ingress.Id);
                return api;
            })
            .Build();

        // Act
        var exception = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        exception.Message.ShouldContain(api.Id.Value, Case.Sensitive);
        exception.Message.ShouldContain(ingress.Id.Value, Case.Sensitive);
        log.ShouldBeEmpty();
    }

    private static ResourceManagerApplication Build(params IResourceManagerProvider[] providers)
        => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).AddPlatform(new TestPlatform(providers)).Build();
}
