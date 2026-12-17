using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerActionTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - ";
    private static readonly TenantId _tenant = new("playground");

    [Theory(DisplayName = Prefix + "InvokeActionAsync: Should dispatch the declared verb after checking address, revision and input")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeActionAsync_WithDeclaredVerb_ShouldDispatchToProvider(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        var provider = new ActionProvider();
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).UsePipeline(provider.Register).Build();
        var resource = new TestResource("owner");
        var address = new ResourceAddress(scope, resource.Id);
        var model = new ResourceModelBuilder(scope).AddResource(resource).Build();
        (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
        var input = JsonElement.Parse("\"now\"");

        var result = (await manager.InvokeActionAsync(address, ActionProvider.Verb, input, 1)).Value.ShouldBeOfType<ResourceReadResult>();

        result.Resource.Metadata["result"].ShouldBe("restart now");
        result.Revision.ShouldBe(2);
        var invocation = provider.Invoked.ShouldHaveSingleItem();
        invocation.Address.ShouldBe(address);
        invocation.Resource.ShouldNotBeSameAs(resource);
        invocation.Revision.ShouldBe(1);
        resource.Metadata.ShouldBeEmpty();
        (await manager.InvokeActionAsync(address, ActionProvider.Verb, input, 1)).Value
            .ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
        (await manager.InvokeActionAsync(address, ActionProvider.Verb, JsonElement.Parse("42"), 2)).Value
            .ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("inputInvalid");
        (await manager.InvokeActionAsync(address, "stop", input, 2)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("refused");
        var foreign = new ResourceAddress(new TenantId("other"), resource.Id);
        (await manager.InvokeActionAsync(foreign, ActionProvider.Verb, input, 2)).Value
            .ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");
        provider.Invoked.Count.ShouldBe(1);
        (await manager.GetScopeAsync(scope)).Value.ShouldBeOfType<ResourceScopeResult>().Revision.ShouldBe(2);
        var unsupported = await Should.ThrowAsync<NotSupportedException>(() => manager.Context.Pipeline.InvokeAsync(model));
        unsupported.Message.ShouldContain(nameof(ResourceModel));
    }

    [Fact(DisplayName = Prefix + "InvokeActionAsync: Should refuse nested writes to any scope on the same store and allow reads")]
    public async Task InvokeActionAsync_WithNestedDeployment_ShouldRefuseReentryWithoutWaiting()
    {
        var target = new TestResource("api");
        var model = new ResourceModelBuilder(_tenant).AddResource(target).Build();
        var address = new ResourceAddress(_tenant, target.Id);
        ResourceManagerApplication? captured = null;
        ResourceManagerError? refused = null;
        ResourceScopeResult? read = null;
        ResourceManagerError? crossScope = null;
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(TestResource.Owners, [])))
            .UsePipeline(p => p.UseTenantAction(TestResource.Owners, "nested", async (action, token) =>
            {
                await Task.Yield();
                refused = (await captured!.DeployAsync(model, 1, token)).Value as ResourceManagerError;
                read = (await captured.GetScopeAsync(_tenant, token)).Value as ResourceScopeResult;
                var other = new ResourceModel(new ApplicationId(_tenant, "other"), []);
                crossScope = (await captured.DeployAsync(other, 0, token)).Value as ResourceManagerError;
                return action.Resource;
            })).Build();
        captured = manager;
        (await manager.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceDeployResult>();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));

        var result = await manager.InvokeActionAsync(address, "nested", JsonElement.Parse("null"), 1, timeout.Token)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(6));

        result.Value.ShouldBeOfType<ResourceReadResult>().Revision.ShouldBe(1);
        refused.ShouldNotBeNull().Code.ShouldBe("refused");
        refused.Message.ShouldContain(_tenant.Value);
        read.ShouldNotBeNull().Revision.ShouldBe(1);
        crossScope.ShouldNotBeNull().Code.ShouldBe("refused");
        crossScope.Message.ShouldBe(refused.Message);
        (await manager.GetScopeAsync(new ApplicationId(_tenant, "other"))).Value.ShouldBeOfType<ResourceManagerError>()
            .Code.ShouldBe("deploymentMissing");
        (await manager.DeployAsync(model, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
    }

    [Fact(DisplayName = Prefix + "InvokeActionAsync: Should refuse an application write through a second manager sharing the tenant writer's store")]
    public async Task InvokeActionAsync_WithNestedCrossScopeWrite_ShouldRefuseItAndCommitTheOuterAction()
    {
        var target = new TestResource("api");
        var address = new ResourceAddress(_tenant, target.Id);
        var model = new ResourceModelBuilder(_tenant).AddResource(target).Build();
        var other = new ResourceModel(new ApplicationId(_tenant, "other"), []);
        var store = new RejectingStore();
        await using var second = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).UseStore(store)
            .AddPlatform(new TestPlatform()).Build();
        ResourceManagerError? nested = null;
        ResourceScopeResult? visible = null;
        await using var first = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).UseStore(store)
            .AddPlatform(new TestPlatform(new RecordingProvider(TestResource.Owners, [])))
            .UsePipeline(pipeline => pipeline.UseTenantAction(TestResource.Owners, "publish", async (context, token) =>
            {
                nested = (await second.DeployAsync(other, 1, token)).Value as ResourceManagerError;
                visible = (await second.GetScopeAsync(other.Scope, token)).Value as ResourceScopeResult;
                context.Resource.Metadata["status"] = "done";
                return context.Resource;
            })).Build();
        (await first.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();
        (await second.DeployAsync(other)).Value.ShouldBeOfType<ResourceDeployResult>();

        var result = await first.InvokeActionAsync(address, "publish", JsonElement.Parse("null"), 1)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        nested.ShouldNotBeNull().Code.ShouldBe("refused");
        nested.Message.ShouldContain(_tenant.Value);
        nested.Message.ShouldNotContain(other.Scope.GetPath());
        visible.ShouldNotBeNull().Revision.ShouldBe(1);
        result.Value.ShouldBeOfType<ResourceReadResult>().Revision.ShouldBe(2);
        (await first.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["status"].ShouldBe("done");
        (await second.DeployAsync(other, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
    }

    [Theory(DisplayName = Prefix + "InvokeActionAsync: Should persist B across a restart and restore the original A on republish")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeActionAsync_WithFileStore_ShouldCommitAndRestoreManifest(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        var directory = Directory.CreateTempSubdirectory();
        var original = new TestResource("owner");
        original.Metadata["result"] = "A";
        var address = new ResourceAddress(scope, original.Id);
        var model = new ResourceModelBuilder(scope).AddResource(original).Build();
        using var input = JsonDocument.Parse("\"B\"");
        try
        {
            await using (var first = Open())
            {
                await first.StartAsync();
                (await first.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
                var result = (await first.InvokeActionAsync(address, "set", input.RootElement, 1)).Value.ShouldBeOfType<ResourceReadResult>();
                result.Revision.ShouldBe(2);
                result.Resource.Metadata["result"].ShouldBe("B");
                original.Metadata["result"].ShouldBe("A");
                result.Resource.Metadata.Clear();
                await first.StopAsync();
            }

            directory.GetFiles().ShouldHaveSingleItem().Extension.ShouldBe(".json");
            await using var second = Open();
            await second.StartAsync();
            var read = (await second.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>();
            read.Resource.Metadata["result"].ShouldBe("B");
            read.Revision.ShouldBe(2);
            (await second.InvokeActionAsync(address, "set", input.RootElement, 2)).Value.ShouldBeOfType<ResourceReadResult>().Revision.ShouldBe(2);
            (await second.InvokeActionAsync(address, "fail", input.RootElement, 2)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("declined");
            (await second.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["result"].ShouldBe("B");
            (await second.DeployAsync(model, 2)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(3);
            var restored = (await second.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>();
            restored.Resource.Metadata["result"].ShouldBe("A");
            restored.Revision.ShouldBe(3);
            await second.StopAsync();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseFileStore(directory.FullName).AddPlatform(new TestPlatform(new RecordingProvider(TestResource.Owners, [])))
            .UsePipeline(pipeline =>
            {
                if (tenant)
                {
                    pipeline.UseTenantAction(TestResource.Owners, "set", ChangeAsync).UseTenantAction(TestResource.Owners, "fail", ChangeAsync);
                }
                else
                {
                    pipeline.UseApplicationAction(TestResource.Owners, "set", ChangeAsync).UseApplicationAction(TestResource.Owners, "fail", ChangeAsync);
                }
            }).Build();

        static Task<ResourceActionResult> ChangeAsync(ResourceActionContext context, System.Threading.CancellationToken cancellationToken)
        {
            context.Resource.Metadata["result"] = context.Input.GetString()!;
            if (context.Action == "fail")
            {
                context.Resource.Metadata.Clear();
                return Task.FromResult<ResourceActionResult>(new ResourceActionError("declined", "Declined."));
            }
            return Task.FromResult<ResourceActionResult>(context.Resource);
        }
    }
}
