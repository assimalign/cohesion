using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerDeployTests
{
    private static readonly TenantId _tenant = new("playground");
    private ResourceScope _scope;

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply a reference before its owner")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithReference_ShouldApplyReferenceFirst(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new ResourceBinding(reference));

        // Act
        var result = (await manager.DeployAsync(Model(owner, reference))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        log.ShouldBe(["plan reference", "plan owner", "reconcile reference", "reconcile owner"]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply nothing when validation fails")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithValidationError_ShouldApplyNothing(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("good"), new TestResource("bad") { Invalid = true }))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("TestInvalid");
        log.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply nothing when a category has no provider")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithoutProvider_ShouldApplyNothing(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var orphan = new TestResource("orphan", new ResourceCategory("tests", "orphan"));

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("owner"), orphan))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        result.Revision.ShouldBe(0);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe("ProviderMissing");
        log.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should reconcile a child with its own provider before its owner")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithChild_ShouldReconcileChildFirstWithItsProvider(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var child = new TestResource("owner", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ProviderResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, log)
        {
            Reconcile = static _ => new ProviderResourceReconcileResult
            {
                State = ProviderResourceReconcileState.Ready,
                Outputs = new Dictionary<string, string> { ["url"] = "http://owner.test" },
            },
        };
        var manager = Build(owners, children);

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("owner")))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        log.ShouldBe(["plan owner", "plan owner", "reconcile owner", "reconcile owner"]);
        children.Reconciled.ShouldHaveSingleItem().Resource.ShouldBeSameAs(child);
        var output = owners.Reconciled.ShouldHaveSingleItem().Outputs.ShouldHaveSingleItem();
        output.Key.ShouldBe(new ResourceOutputReference(new ResourceAddress(_scope, child.Id), "url"));
        output.Value.ShouldBe("http://owner.test");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should refuse a child that plans children")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithNestedChild_ShouldReportErrorAndApplyNothing(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var child = new TestResource("child", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ProviderResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, log) { Plan = _ => new ProviderResourcePlan { Children = [child] } };
        var manager = Build(owners, children);

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("owner")))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("ChildNested");
        log.ShouldNotContain(entry => entry.StartsWith("reconcile", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should stop the apply at a failed resource")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithFailedReconcile_ShouldStopAndKeepRevision(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Reconcile = static context => new ProviderResourceReconcileResult
            {
                State = context.Resource.Name == "first" ? ProviderResourceReconcileState.Failed : ProviderResourceReconcileState.Ready,
            },
        };
        var manager = Build(owners);

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("first"), new TestResource("second")))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("ReconcileFailed");
        log.ShouldNotContain("reconcile second");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should release removed resources in reverse apply order")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithRemovedResources_ShouldReleaseInReverseOrder(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var child = new TestResource("owner", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = resource => resource.Name == "owner" ? new ProviderResourcePlan { Children = [child] } : new ProviderResourcePlan(),
        };
        var manager = Build(owners, new RecordingProvider(TestResource.Children, log));
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new ResourceBinding(reference));
        await manager.DeployAsync(Model(owner, reference, new TestResource("kept")));
        log.Clear();

        // Act
        var result = (await manager.DeployAsync(Model(new TestResource("kept")))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        log.Where(static entry => entry.StartsWith("release", StringComparison.Ordinal))
            .ShouldBe(["release owner", "release owner", "release reference"]);
        log.IndexOf("release owner").ShouldBeGreaterThan(log.IndexOf("reconcile kept"));
        (await manager.GetResourceAsync(new ResourceAddress(_scope, owner.Id))).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("resourceMissing");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should raise the revision on each deploy")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_Twice_ShouldRaiseRevision(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var manager = Build(new RecordingProvider(TestResource.Owners, []));

        // Act
        var first = (await manager.DeployAsync(Model(new TestResource("one")))).Value.ShouldBeOfType<ResourceDeployResult>();
        var second = (await manager.DeployAsync(Model(new TestResource("one")))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        first.Revision.ShouldBe(1);
        second.Revision.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse a builder without a tenant")]
    public void Build_WithoutTenant_ShouldThrow()
    {
        // Arrange
        var builder = ResourceManagerApplication.CreateBuilder().AddPlatform(new TestPlatform());

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("Call UseTenant");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - UseTenant: Should refuse a second tenant")]
    public void UseTenant_Twice_ShouldThrow()
    {
        // Arrange
        var builder = ResourceManagerApplication.CreateBuilder().AddPlatform(new TestPlatform());
        builder.UseTenant(_tenant.Name).ShouldBeSameAs(builder);

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.UseTenant("other")).Message.ShouldContain("UseTenant was called more than once");
        builder.Build().Context.Tenant.ShouldBe(_tenant);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should refuse another tenant without applying or storing anything")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithAnotherTenant_ShouldReturnErrorAndApplyNothing(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        ResourceScope foreign = tenant ? new TenantId("other") : new ApplicationId(new TenantId("other"), "storefront");
        var resource = new TestResource("owner");
        var model = new ResourceModelBuilder(foreign).AddResource(resource).Build();
        var address = new ResourceAddress(foreign, resource.Id);

        // Act
        var result = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        result.Revision.ShouldBe(0);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("TenantMismatch");
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Message.ShouldContain("'other'");
        diagnostic.Message.ShouldNotContain(_tenant.Name.Value);
        log.ShouldBeEmpty();
        (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Requests: Should treat another tenant as an undeployed application")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requests_WithAnotherTenant_ShouldMatchUndeployedApplication(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var manager = Build();
        ResourceScope foreign = tenant ? new TenantId("other") : new ApplicationId(new TenantId("other"), "storefront");
        var empty = ResourceManagerApplication.CreateBuilder().UseTenant("other").AddPlatform(new TestPlatform()).Build();
        var address = new ResourceAddress(foreign, new TestResource("owner").Id);
        var change = new ResourceChangeRequest(address, 0, new ResourcePatchDocument([]));


        // Act
        var foreignRead = (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceManagerError>();
        var missingRead = (await empty.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceManagerError>();
        var foreignChange = (await manager.ChangeAsync(change)).Value.ShouldBeOfType<ResourceManagerError>();
        var missingChange = (await empty.ChangeAsync(change)).Value.ShouldBeOfType<ResourceManagerError>();
        var foreignAction = (await manager.InvokeActionAsync(address, "restart", default, 0)).Value.ShouldBeOfType<ResourceManagerError>();
        var missingAction = (await empty.InvokeActionAsync(address, "restart", default, 0)).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        foreignRead.Message.ShouldBe(missingRead.Message);
        foreignChange.Message.ShouldBe(missingChange.Message);
        foreignAction.Message.ShouldBe(missingAction.Message);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse a builder without a platform")]
    public void Build_WithoutPlatform_ShouldThrow()
    {
        Should.Throw<InvalidOperationException>(() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).Build()).Message.ShouldContain("AddPlatform");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse two platforms")]
    public void Build_WithTwoPlatforms_ShouldThrow()
    {
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).AddPlatform(new TestPlatform()).AddPlatform(new TestPlatform());

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("more than once");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse two providers for one category")]
    public void Build_WithDuplicateCategory_ShouldThrow()
    {
        var builder = ResourceManagerApplication.CreateBuilder()
            .UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(TestResource.Owners, [])))
            .AddProvider(_ => new RecordingProvider(TestResource.Owners, []));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("tests");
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
