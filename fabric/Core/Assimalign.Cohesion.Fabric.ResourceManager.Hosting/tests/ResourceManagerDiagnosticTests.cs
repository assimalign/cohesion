using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerDiagnosticTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource of a validation diagnostic and keep its property path")]
    public async Task DeployAsync_WithSecondResourceInvalid_ShouldNameSecondResource()
    {
        // Arrange
        var manager = Build(new RecordingProvider(TestResource.Owners, []));
        var second = new TestResource("second") { Invalid = true, InvalidPath = "settings.value" };

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("first"), second));

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("TestInvalid");
        diagnostic.Resource.ShouldBe(second.Id);
        diagnostic.Path.ShouldBe("settings.value");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should stamp a provider diagnostic without a resource with the reconciled child")]
    public async Task DeployAsync_WithProviderDiagnosticWithoutResource_ShouldStampResource()
    {
        // Arrange
        var log = new List<string>();
        var child = new TestResource("worker", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, log)
        {
            Reconcile = static _ => new ResourceReconcileResult
            {
                State = ResourceReconcileState.Ready,
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, "TestSlow", "slow", "replicas")],
            },
        };
        var manager = Build(owners, children);

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("owner")));

        // Assert
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("TestSlow");
        diagnostic.Resource.ShouldBe(child.Id);
        diagnostic.Path.ShouldBe("replicas");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should keep the resource a provider set on its diagnostic")]
    public async Task DeployAsync_WithProviderDiagnosticWithResource_ShouldKeepResource()
    {
        // Arrange
        var named = new ResourceId("elsewhere", TestResource.Owners);
        var owners = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = _ => new ResourceReconcileResult
            {
                State = ResourceReconcileState.Ready,
                Diagnostics = [new ResourceDiagnostic(ResourceDiagnosticSeverity.Warning, "TestShared", "shared") { Resource = named }],
            },
        };
        var manager = Build(owners);

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("owner")));

        // Assert
        result.Diagnostics.ShouldHaveSingleItem().Resource.ShouldBe(named);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource on a missing provider and not in the path")]
    public async Task DeployAsync_WithoutProvider_ShouldNameResource()
    {
        // Arrange
        var manager = Build(new RecordingProvider(TestResource.Owners, []));
        var orphan = new TestResource("orphan", new ResourceCategory("tests", "orphan"));

        // Act
        var result = await manager.DeployAsync(Model(orphan));

        // Assert
        AssertOwn(result.Diagnostics.ShouldHaveSingleItem(), "ProviderMissing", orphan.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the child that plans children")]
    public async Task DeployAsync_WithNestedChild_ShouldNameChild()
    {
        // Arrange
        var child = new TestResource("child", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, []) { Plan = _ => new ResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, []) { Plan = _ => new ResourcePlan { Children = [child] } };
        var manager = Build(owners, children);

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("owner")));

        // Assert
        AssertOwn(result.Diagnostics.ShouldHaveSingleItem(), "ChildNested", child.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource whose reconcile failed")]
    public async Task DeployAsync_WithFailedReconcile_ShouldNameResource()
    {
        // Arrange
        var owners = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = static _ => new ResourceReconcileResult { State = ResourceReconcileState.Failed },
        };
        var manager = Build(owners);
        var first = new TestResource("first");

        // Act
        var result = await manager.DeployAsync(Model(first));

        // Assert
        AssertOwn(result.Diagnostics.ShouldHaveSingleItem(), "ReconcileFailed", first.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should name the resource whose release is incomplete")]
    public async Task DeployAsync_WithIncompleteRelease_ShouldNameResource()
    {
        // Arrange
        var owners = new RecordingProvider(TestResource.Owners, []) { Release = static _ => false };
        var manager = Build(owners);
        var removed = new TestResource("removed");
        await manager.DeployAsync(Model(removed, new TestResource("kept")));

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("kept")));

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

    private static ResourceManagerHost Build(params IResourceManagerProvider[] providers)
        => ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(providers)).Build();

    private static ResourceModel Model(params IResource[] resources)
    {
        var builder = new ResourceModelBuilder(_application);
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }
}
