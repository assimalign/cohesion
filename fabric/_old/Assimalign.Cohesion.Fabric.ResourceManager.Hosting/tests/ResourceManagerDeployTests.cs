using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerDeployTests
{
    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply a reference before its owner")]
    public async Task DeployAsync_WithReference_ShouldApplyReferenceFirst()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new ResourceBinding(reference));

        // Act
        var result = await manager.DeployAsync(Model(owner, reference));

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        log.ShouldBe(["plan reference", "plan owner", "reconcile reference", "reconcile owner"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply nothing when validation fails")]
    public async Task DeployAsync_WithValidationError_ShouldApplyNothing()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("good"), new TestResource("bad") { Invalid = true }));

        // Assert
        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("TestInvalid");
        log.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should apply nothing when a category has no provider")]
    public async Task DeployAsync_WithoutProvider_ShouldApplyNothing()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var orphan = new TestResource("orphan", new ResourceCategory("tests", "orphan"));

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("owner"), orphan));

        // Assert
        result.Revision.ShouldBe(0);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe("ProviderMissing");
        log.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should reconcile a child with its own provider before its owner")]
    public async Task DeployAsync_WithChild_ShouldReconcileChildFirstWithItsProvider()
    {
        // Arrange
        var log = new List<string>();
        var child = new TestResource("owner", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, log)
        {
            Reconcile = static _ => new ResourceReconcileResult
            {
                State = ResourceReconcileState.Ready,
                Outputs = new Dictionary<string, string> { ["url"] = "http://owner.test" },
            },
        };
        var manager = Build(owners, children);

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("owner")));

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        log.ShouldBe(["plan owner", "plan owner", "reconcile owner", "reconcile owner"]);
        children.Reconciled.ShouldHaveSingleItem().Resource.ShouldBeSameAs(child);
        var output = owners.Reconciled.ShouldHaveSingleItem().Outputs.ShouldHaveSingleItem();
        output.Key.ShouldBe(new ResourceOutputReference("playground", "storefront", child.Id, "url"));
        output.Value.ShouldBe("http://owner.test");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should refuse a child that plans children")]
    public async Task DeployAsync_WithNestedChild_ShouldReportErrorAndApplyNothing()
    {
        // Arrange
        var log = new List<string>();
        var child = new TestResource("child", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log) { Plan = _ => new ResourcePlan { Children = [child] } };
        var children = new RecordingProvider(TestResource.Children, log) { Plan = _ => new ResourcePlan { Children = [child] } };
        var manager = Build(owners, children);

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("owner")));

        // Assert
        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("ChildNested");
        log.ShouldNotContain(entry => entry.StartsWith("reconcile", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should stop the apply at a failed resource")]
    public async Task DeployAsync_WithFailedReconcile_ShouldStopAndKeepRevision()
    {
        // Arrange
        var log = new List<string>();
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Reconcile = static context => new ResourceReconcileResult
            {
                State = context.Resource.Name == "first" ? ResourceReconcileState.Failed : ResourceReconcileState.Ready,
            },
        };
        var manager = Build(owners);

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("first"), new TestResource("second")));

        // Assert
        result.Revision.ShouldBe(0);
        result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("ReconcileFailed");
        log.ShouldNotContain("reconcile second");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should release removed resources in reverse apply order")]
    public async Task DeployAsync_WithRemovedResources_ShouldReleaseInReverseOrder()
    {
        // Arrange
        var log = new List<string>();
        var child = new TestResource("owner", TestResource.Children);
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = resource => resource.Name == "owner" ? new ResourcePlan { Children = [child] } : new ResourcePlan(),
        };
        var manager = Build(owners, new RecordingProvider(TestResource.Children, log));
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new ResourceBinding(reference));
        await manager.DeployAsync(Model(owner, reference, new TestResource("kept")));
        log.Clear();

        // Act
        var result = await manager.DeployAsync(Model(new TestResource("kept")));

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        log.Where(static entry => entry.StartsWith("release", StringComparison.Ordinal))
            .ShouldBe(["release owner", "release owner", "release reference"]);
        log.IndexOf("release owner").ShouldBeGreaterThan(log.IndexOf("reconcile kept"));
        await Should.ThrowAsync<KeyNotFoundException>(async () =>
            await manager.GetResourceAsync(new ResourceAddress(_application, owner.Id)));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should raise the revision on each deploy")]
    public async Task DeployAsync_Twice_ShouldRaiseRevision()
    {
        // Arrange
        var manager = Build(new RecordingProvider(TestResource.Owners, []));

        // Act
        var first = await manager.DeployAsync(Model(new TestResource("one")));
        var second = await manager.DeployAsync(Model(new TestResource("one")));

        // Assert
        first.Revision.ShouldBe(1);
        second.Revision.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse a builder without a tenant")]
    public void Build_WithoutTenant_ShouldThrow()
    {
        // Arrange
        var builder = ResourceManagerBuilder.Create().AddPlatform(new TestPlatform());

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("Call UseTenant");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - UseTenant: Should refuse a second tenant")]
    public void UseTenant_Twice_ShouldThrow()
    {
        // Arrange
        var builder = ResourceManagerBuilder.Create().AddPlatform(new TestPlatform());
        builder.UseTenant(_application.Tenant.Name).ShouldBeSameAs(builder);

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.UseTenant("other")).Message.ShouldContain("UseTenant was called more than once");
        builder.Build().Context.Tenant.ShouldBe(_application.Tenant);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - DeployAsync: Should refuse another tenant without applying or storing anything")]
    public async Task DeployAsync_WithAnotherTenant_ShouldReturnErrorAndApplyNothing()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(new RecordingProvider(TestResource.Owners, log));
        var foreign = new ApplicationId(new TenantId("other"), _application.Name);
        var resource = new TestResource("owner");
        var model = new ResourceModelBuilder(foreign).AddResource(resource).Build();
        var address = new ResourceAddress(foreign, resource.Id);

        // Act
        var result = await manager.DeployAsync(model);

        // Assert
        result.Revision.ShouldBe(0);
        var diagnostic = result.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("TenantMismatch");
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Message.ShouldContain("'other'");
        diagnostic.Message.ShouldNotContain(_application.Tenant.Name.Value);
        log.ShouldBeEmpty();
        await Should.ThrowAsync<KeyNotFoundException>(async () => await manager.GetResourceAsync(address));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Requests: Should treat another tenant as an undeployed application")]
    public async Task Requests_WithAnotherTenant_ShouldMatchUndeployedApplication()
    {
        // Arrange
        var manager = Build();
        var foreign = new ApplicationId(new TenantId("other"), _application.Name);
        var empty = ResourceManagerBuilder.Create().UseTenant(foreign.Tenant.Name).AddPlatform(new TestPlatform()).Build();
        var address = new ResourceAddress(foreign, new TestResource("owner").Id);
        var change = new ResourceChangeRequest(address, 0, new ResourcePatchDocument([]));
        var action = new ResourceActionRequest(foreign.Tenant, foreign, address.Resource, 0, ActionProvider.Verb, "now");

        // Act
        var foreignRead = await Should.ThrowAsync<KeyNotFoundException>(async () => await manager.GetResourceAsync(address));
        var missingRead = await Should.ThrowAsync<KeyNotFoundException>(async () => await empty.GetResourceAsync(address));
        var foreignChange = await Should.ThrowAsync<KeyNotFoundException>(async () => await manager.ChangeAsync(change));
        var missingChange = await Should.ThrowAsync<KeyNotFoundException>(async () => await empty.ChangeAsync(change));
        var foreignAction = await Should.ThrowAsync<KeyNotFoundException>(async () => await manager.InvokeActionAsync(action));
        var missingAction = await Should.ThrowAsync<KeyNotFoundException>(async () => await empty.InvokeActionAsync(action));

        // Assert
        foreignRead.Message.ShouldBe(missingRead.Message);
        foreignChange.Message.ShouldBe(missingChange.Message);
        foreignAction.Message.ShouldBe(missingAction.Message);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse a builder without a platform")]
    public void Build_WithoutPlatform_ShouldThrow()
    {
        Should.Throw<InvalidOperationException>(() => ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).Build()).Message.ShouldContain("AddPlatform");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse two platforms")]
    public void Build_WithTwoPlatforms_ShouldThrow()
    {
        var builder = ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform()).AddPlatform(new TestPlatform());

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("more than once");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - Build: Should refuse two providers for one category")]
    public void Build_WithDuplicateCategory_ShouldThrow()
    {
        var builder = ResourceManagerBuilder.Create()
            .UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(TestResource.Owners, [])))
            .AddProvider(_ => new RecordingProvider(TestResource.Owners, []));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("tests");
    }

    private static ResourceManagerHost Build(params IResourceProvider[] providers)
        => ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(providers)).Build();

    private static ResourceModel Model(params Resource[] resources)
    {
        var builder = new ResourceModelBuilder(_application);
        foreach (var resource in resources)
        {
            builder.AddResource(resource);
        }
        return builder.Build();
    }
}
