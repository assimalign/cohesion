using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerDiagnosticTests
{
    private static readonly TenantId _tenant = new("playground");
    private ResourceScope _scope;

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource of a validation diagnostic and keep its property path")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithSecondResourceInvalid_ShouldNameSecondResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var manager = Build(new RecordingProvider(TestResource.Owners, []));
        var second = new TestResource("second") { Invalid = true, InvalidPath = "settings.value" };

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("first"), second))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("TestInvalid");
        diagnostic.Resource.ShouldBe(second.Id);
        diagnostic.Path.ShouldBe("settings.value");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should stamp a provider diagnostic without a resource with the reconciled child")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithProviderDiagnosticWithoutResource_ShouldStampResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var child = new TestResource("worker", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ProviderResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, log)
        {
            Reconcile = static _ => new ProviderResourceReconcileResult
            {
                State = ProviderResourceReconcileState.Ready,
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, "TestSlow", "slow", "replicas")],
            },
        };
        var manager = Build(owners, children);

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("owner")))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("TestSlow");
        diagnostic.Resource.ShouldBe(child.Id);
        diagnostic.Path.ShouldBe("replicas");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should keep the resource a provider set on its diagnostic")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithProviderDiagnosticWithResource_ShouldKeepResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var named = new ResourceId("elsewhere", TestResource.Owners);
        var owners = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = _ => new ProviderResourceReconcileResult
            {
                State = ProviderResourceReconcileState.Ready,
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, "TestShared", "shared") { Resource = named }],
            },
        };
        var manager = Build(owners);

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("owner")))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldHaveSingleItem().Resource.ShouldBe(named);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource on a missing provider and not in the path")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithoutProvider_ShouldNameResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var manager = Build(new RecordingProvider(TestResource.Owners, []));
        var orphan = new TestResource("orphan", new ResourceCategory("tests", "orphan"));

        // Act
        var result = (await manager.DeployAsync(Model(orphan))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        result.Code.ShouldBe("invalidModel");
        AssertOwn(result.Diagnostics.ShouldHaveSingleItem(), "ProviderMissing", orphan.Id);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the child that plans children")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithNestedChild_ShouldNameChild(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var child = new TestResource("child", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, []) { Plan = _ => new ProviderResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, []) { Plan = _ => new ProviderResourcePlan { Children = [child] } };
        var manager = Build(owners, children);

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("owner")))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        AssertOwn(result.Diagnostics.ShouldHaveSingleItem(), "ChildNested", child.Id);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource whose reconcile failed")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithFailedReconcile_ShouldNameResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var owners = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = static _ => new ProviderResourceReconcileResult { State = ProviderResourceReconcileState.Failed },
        };
        var manager = Build(owners);
        var first = new TestResource("first");

        // Act
        var result = (await manager.DeployAsync(Model(first))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        AssertOwn(result.Diagnostics.ShouldHaveSingleItem(), "ReconcileFailed", first.Id);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource whose release is incomplete")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithIncompleteRelease_ShouldNameResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var owners = new RecordingProvider(TestResource.Owners, []) { Release = static _ => false };
        var manager = Build(owners);
        var removed = new TestResource("removed");
        await manager.DeployAsync(Model(removed, new TestResource("kept")));

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("kept")))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Warning);
        diagnostic.Code.ShouldBe("ReleaseIncomplete");
        diagnostic.Resource.ShouldBe(removed.Id);
        diagnostic.Path.ShouldBeNull();
    }

    private static void AssertOwn(ResourceDiagnostic diagnostic, string code, ResourceId resource)
    {
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe(code);
        diagnostic.Resource.ShouldBe(resource);
        diagnostic.Path.ShouldBeNull();
    }

    private static ResourceManagerApplication Build(params IResourceManagerProvider[] providers)
        => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).AddPlatform(new TestPlatform(providers)).Build();

    private ResourceModel Model(params Resource[] resources)
    {
        var builder = new ResourceModelBuilder(_scope);
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }
}
