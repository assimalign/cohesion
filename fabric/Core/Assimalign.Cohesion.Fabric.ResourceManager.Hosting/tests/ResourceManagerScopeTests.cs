using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerScopeTests
{
    private const string Prefix = "Cohesion Test [Fabric.ResourceManager.Hosting] - ";
    private static readonly TenantId _tenant = new("contoso");
    private static readonly ApplicationId _application = new(_tenant, "storefront");

    [Theory(DisplayName = Prefix + "DeployAsync: Should serialize concurrent writes and reject the stale writer before planning")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithConcurrentWriters_ShouldCheckRevisionInsideGate(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var model = new ResourceModelBuilder(scope).AddResource(new TestResource("target")).Build();
        var clock = new ReadinessTimeProvider();
        var polls = 0;
        var log = new List<string>();
        var provider = new RecordingProvider(TestResource.Owners, log)
        {
            Reconcile = _ => new ProviderResourceReconcileResult
            {
                State = ++polls == 1 ? ProviderResourceReconcileState.Pending : ProviderResourceReconcileState.Ready
            }
        };
        await using var manager = ResourceManagerApplication.CreateBuilder(clock).UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).Build();

        var first = manager.DeployAsync(model, 0).AsTask();
        var second = manager.DeployAsync(model, 0).AsTask();
        first.IsCompleted.ShouldBeFalse();
        second.IsCompleted.ShouldBeFalse();
        log.ShouldBe(["plan target", "reconcile target"]);
        await clock.AdvanceToNextTimerAsync();

        (await first.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
        log.ShouldBe(["plan target", "reconcile target", "reconcile target"]);
        log.Clear();
        (await manager.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
        (await manager.DeleteAsync(scope, 0)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
        log.ShouldBeEmpty();
        (await manager.DeployAsync(model, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(2);
        log.ShouldBe(["plan target", "reconcile target"]);
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should serialize independent managers using the same file store")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithIndependentManagers_ShouldRejectTheStaleFileWriterBeforePlanning(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var directory = Directory.CreateTempSubdirectory();
        var model = new ResourceModelBuilder(scope).AddResource(new TestResource("target")).Build();
        var clock = new ReadinessTimeProvider();
        var polls = 0;
        var firstProvider = new RecordingProvider(TestResource.Owners, [])
        {
            Reconcile = _ => new ProviderResourceReconcileResult
            {
                State = ++polls == 1 ? ProviderResourceReconcileState.Pending : ProviderResourceReconcileState.Ready
            }
        };
        var secondLog = new List<string>();
        try
        {
            await using var first = Open(firstProvider);
            await using var second = Open(new RecordingProvider(TestResource.Owners, secondLog));
            var publishing = first.DeployAsync(model, 0).AsTask();
            var waiting = second.DeployAsync(model, 0).AsTask();
            publishing.IsCompleted.ShouldBeFalse();
            waiting.IsCompleted.ShouldBeFalse();
            await clock.AdvanceToNextTimerAsync();

            (await publishing.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
            (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
            secondLog.ShouldBeEmpty();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open(RecordingProvider provider) => ResourceManagerApplication.CreateBuilder(clock)
            .UseTenant(_tenant.Name).AddPlatform(new TestPlatform(provider)).UseFileStore(directory.FullName).Build();
    }

    [Theory(DisplayName = Prefix + "DeleteAsync: Should release the committed children and owners in reverse order after restart")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAsync_WithTwoScopes_ShouldReleaseOnlyTheAddressedScope(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        ResourceScope other = tenant ? _application : _tenant;
        var released = new List<ResourceAddress>();
        var directory = Directory.CreateTempSubdirectory();
        var owners = new RecordingProvider(TestResource.Owners, [])
        {
            Plan = resource => resource.Name == "api"
                ? new ProviderResourcePlan { Children = [new TestResource("program", TestResource.Children)] }
                : new ProviderResourcePlan(),
            Release = operation =>
            {
                if (operation.Resource.Name == "api")
                {
                    operation.Plan.Children.ShouldHaveSingleItem().Name.Value.ShouldBe("program");
                }
                released.Add(operation.Address);
                return true;
            }
        };
        var children = new RecordingProvider(TestResource.Children, [])
        {
            Release = operation => { released.Add(operation.Address); return true; }
        };
        try
        {
            await using (var first = Open())
            {
                (await first.DeployAsync(Model(scope))).Value.ShouldBeOfType<ResourceDeployResult>();
                (await first.DeployAsync(Model(other))).Value.ShouldBeOfType<ResourceDeployResult>();
                (await first.ListScopesAsync()).Value.ShouldBeAssignableTo<IReadOnlyList<ResourceScopeSummary>>().ShouldNotBeNull().Count.ShouldBe(2);
            }
            await using var manager = Open();
            var snapshot = (await manager.Context.Store.GetAsync(scope)).ShouldNotBeNull();
            snapshot.Resources.Select(item => item.Id.Name.Value).ShouldBe(["data", "program", "api"]);
            snapshot.Resources[1].Owner.ShouldBe(snapshot.Resources[2].Id);
            (await manager.Context.Store.TryDeleteAsync(scope, 0)).ShouldBeFalse();
            (await manager.Context.Store.TryCommitAsync(snapshot, 0)).ShouldBeFalse();
            (await manager.DeleteAsync(scope, 1)).Value.ShouldBeOfType<ResourceDeployResult>().Diagnostics.ShouldBeEmpty();

            released.Select(address => address.Resource.Name.Value).ShouldBe(["api", "program", "data"]);
            released.ShouldAllBe(address => address.Scope.Equals(scope));
            (await manager.GetScopeAsync(scope)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");
            (await manager.GetScopeAsync(other)).Value.ShouldBeOfType<ResourceScopeResult>().Revision.ShouldBe(1);
            (await manager.ListScopesAsync()).Value.ShouldBeAssignableTo<IReadOnlyList<ResourceScopeSummary>>().ShouldNotBeNull().ShouldHaveSingleItem().Scope.GetPath().ShouldBe(other.GetPath());
            directory.GetFiles().ShouldHaveSingleItem();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseFileStore(directory.FullName).AddPlatform(new TestPlatform(owners, children)).Build();

        static ResourceModel Model(ResourceScope owner)
        {
            var api = new TestResource("api");
            var data = new TestResource("data");
            api.Bind(new ResourceBinding(data));
            return new ResourceModelBuilder(owner).AddResource(api).AddResource(data).Build();
        }
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should resolve an external output from its committed scope and reject missing values before planning")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithExternalReference_ShouldUseOnlyReadyCommittedOutputs(bool tenant)
    {
        ResourceScope source = tenant ? _tenant : _application;
        ResourceScope destination = tenant ? _application : _tenant;
        var directory = Directory.CreateTempSubdirectory();
        var log = new List<string>();
        var provider = new RecordingProvider(ResourceCategory.WebApp, log)
        {
            Reconcile = operation => new ProviderResourceReconcileResult
            {
                State = ProviderResourceReconcileState.Ready,
                Outputs = operation.Resource.Name == "catalog"
                    ? new Dictionary<string, string> { ["url"] = "https://catalog.test" } : new Dictionary<string, string>()
            }
        };
        var catalog = Web("catalog");
        var client = Web("client");
        client.Properties!.UpstreamUrl = catalog.ReferenceUrl(source);
        var reference = new ResourceOutputReference(new ResourceAddress(source, catalog.Id), "url");
        var input = new ResourceModelBuilder(destination).AddResource(client).Build();
        try
        {
            await using (var first = Open())
            {
                var missing = (await first.DeployAsync(input)).Value.ShouldBeOfType<ResourceManagerError>();
                missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("OutputMissing");
                log.ShouldBeEmpty();
                (await first.DeployAsync(new ResourceModelBuilder(source).AddResource(catalog).Build())).Value
                    .ShouldBeOfType<ResourceDeployResult>();
            }

            await using var second = Open();
            log.Clear();
            (await second.DeployAsync(input)).Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
            provider.Reconciled.Last().Outputs[reference].ShouldBe("https://catalog.test");
            log.ShouldBe(["plan client", "reconcile client"]);
            (await second.Context.Store.GetAsync(destination)).ShouldNotBeNull().Outputs.ShouldBeEmpty();
            (await second.DeployAsync(new ResourceModel(source, []), 1)).Value.ShouldBeOfType<ResourceDeployResult>();
            log.Clear();
            var removed = (await second.DeployAsync(input, 1)).Value.ShouldBeOfType<ResourceManagerError>();
            removed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("OutputMissing");
            removed.Revision.ShouldBe(1);
            log.ShouldBeEmpty();
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseFileStore(directory.FullName).AddPlatform(new TestPlatform(provider)).Build();
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should order local outputs and re-admit dependents after actions and patches")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithLocalOutput_ShouldReconcileTheWholeModelOnChange(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var log = new List<string>();
        var provider = new RecordingProvider(ResourceCategory.WebApp, log)
        {
            Reconcile = operation => new ProviderResourceReconcileResult
            {
                State = ProviderResourceReconcileState.Ready,
                Outputs = new Dictionary<string, string> { ["url"] = "https://catalog.test" }
            }
        };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp)
            .UsePipeline(pipeline => pipeline.UseTenantAction(ResourceCategory.WebApp, "tag", TagAsync)
                .UseApplicationAction(ResourceCategory.WebApp, "tag", TagAsync)).Build();
        var catalog = Web("catalog");
        var client = Web("client");
        client.Properties!.UpstreamUrl = catalog.ReferenceUrl(scope);
        var address = new ResourceAddress(scope, catalog.Id);
        var model = new ResourceModelBuilder(scope).AddResource(client).AddResource(catalog).Build();
        string[] expected = ["plan catalog", "plan client", "reconcile catalog", "reconcile client"];

        (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();
        log.ShouldBe(expected);
        provider.Reconciled[1].Outputs[new ResourceOutputReference(address, "url")].ShouldBe("https://catalog.test");
        log.Clear();
        (await manager.InvokeActionAsync(address, "tag", JsonElement.Parse("null"), 1)).Value.ShouldBeOfType<ResourceReadResult>().Revision.ShouldBe(2);
        log.ShouldBe(expected);
        log.Clear();
        var patch = new ResourcePatchDocument<WebResourceProperties>().Replace(properties => properties.Program, new ProgramInfo { ProjectPath = "new.csproj" });
        (await manager.ChangeAsync(new ResourceChangeRequest(address, 2, patch))).Value.ShouldBeOfType<ResourceChangeResult>().Revision.ShouldBe(3);
        log.ShouldBe(expected);
        (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["tag"].ShouldBe("updated");

        static Task<ResourceActionResult> TagAsync(ResourceActionContext action, System.Threading.CancellationToken token)
        {
            action.Resource.Metadata["tag"] = "updated";
            return Task.FromResult<ResourceActionResult>(action.Resource);
        }
    }

    [Fact(DisplayName = Prefix + "Build: Should require a selection when registering multiple platforms and use only the selected providers")]
    public async Task Build_WithSeveralPlatforms_ShouldRequireExplicitSelection()
    {
        var selected = new RecordingProvider(TestResource.Owners, []);
        var other = new RecordingProvider(TestResource.Owners, []);
        ResourceManagerApplicationBuilder CreateBuilder() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(other)).AddPlatform(_ => new TestPlatform(selected) { Name = "target" });
        var builder = CreateBuilder();
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("UsePlatform");
        Should.Throw<InvalidOperationException>(() => builder.UsePipeline(pipeline => pipeline.UsePlatform("Target")))
            .Message.ShouldBe(ResourceManagerErrorMessages.BuilderAlreadyBuilt);
        await using var manager = CreateBuilder().UsePipeline(pipeline => pipeline.UsePlatform("Target")).Build();
        (await manager.DeployAsync(new ResourceModelBuilder(_tenant).AddResource(new TestResource("one")).Build())).Value
            .ShouldBeOfType<ResourceDeployResult>();
        selected.Reconciled.ShouldHaveSingleItem();
        other.Reconciled.ShouldBeEmpty();
    }

    [Theory(DisplayName = Prefix + "ChangeAsync: Should retain the last manifest when the store rejects a patch or action")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithRejectedCommit_ShouldLeaveThePriorRevisionVisible(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var store = new RejectingStore();
        var provider = new RecordingProvider(ResourceCategory.WebApp, []);
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseStore(store).AddPlatform(new TestPlatform(provider)).AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp)
            .UsePipeline(pipeline => pipeline.UseTenantAction(ResourceCategory.WebApp, "tag", TagAsync)
                .UseApplicationAction(ResourceCategory.WebApp, "tag", TagAsync)).Build();
        var web = Web("client");
        var address = new ResourceAddress(scope, web.Id);
        (await manager.DeployAsync(new ResourceModelBuilder(scope).AddResource(web).Build(), 0)).Value
            .ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
        store.RejectCommit = true;

        (await manager.InvokeActionAsync(address, "tag", JsonElement.Parse("null"), 1)).Value
            .ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");
        var patch = new ResourcePatchDocument<WebResourceProperties>().Replace(properties => properties.Program,
            new ProgramInfo { ProjectPath = "rejected.csproj" });
        (await manager.ChangeAsync(new ResourceChangeRequest(address, 1, patch))).Value
            .ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("revisionConflict");

        var read = (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>();
        read.Revision.ShouldBe(1);
        read.Resource.Metadata.ContainsKey("tag").ShouldBeFalse();
        read.Resource.ShouldBeOfType<WebResource>().Properties!.Program.ProjectPath.ShouldBe("web.csproj");
        provider.Reconciled.Count.ShouldBe(3);

        static Task<ResourceActionResult> TagAsync(ResourceActionContext action, System.Threading.CancellationToken token)
        {
            action.Resource.Metadata["tag"] = "rejected";
            return Task.FromResult<ResourceActionResult>(action.Resource);
        }
    }

    [Theory(DisplayName = Prefix + "DeployAsync: Should retry a failed child release after the owner changes and the manager restarts")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithIncompleteChildRelease_ShouldRetryOnlyTheRemovedChild(bool tenant)
    {
        ResourceScope scope = tenant ? _tenant : _application;
        var directory = Directory.CreateTempSubdirectory();
        var child = new TestResource("child", TestResource.Children);
        var keepChild = true;
        var releases = 0;
        var owner = new RecordingProvider(TestResource.Owners, [])
        {
            Plan = _ => new ProviderResourcePlan { Children = keepChild ? [child] : [] }
        };
        var children = new RecordingProvider(TestResource.Children, [])
        {
            Release = operation =>
            {
                operation.Address.ShouldBe(new ResourceAddress(scope, child.Id));
                return ++releases == 2;
            }
        };
        var model = new ResourceModelBuilder(scope).AddResource(new TestResource("owner")).Build();
        try
        {
            await using (var first = Open())
            {
                (await first.DeployAsync(model, 0)).Value.ShouldBeOfType<ResourceDeployResult>();
                keepChild = false;
                var result = (await first.DeployAsync(model, 1)).Value.ShouldBeOfType<ResourceDeployResult>();
                result.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("ReleaseIncomplete");
                result.Revision.ShouldBe(2);
            }

            await using var next = Open();
            var snapshot = (await next.Context.Store.GetAsync(scope)).ShouldNotBeNull();
            snapshot.PendingReleases.ShouldHaveSingleItem().Id.ShouldBe(child.Id);
            (await next.GetResourceAsync(new ResourceAddress(scope, child.Id))).Value.ShouldBeOfType<ResourceManagerError>();
            (await next.DeployAsync(model, 2)).Value.ShouldBeOfType<ResourceDeployResult>().Diagnostics.ShouldBeEmpty();
            (await next.Context.Store.GetAsync(scope)).ShouldNotBeNull().PendingReleases.ShouldBeEmpty();
            (await next.DeployAsync(model, 3)).Value.ShouldBeOfType<ResourceDeployResult>();
            releases.ShouldBe(2);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        ResourceManagerApplication Open() => ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .UseFileStore(directory.FullName).AddPlatform(new TestPlatform(owner, children)).Build();
    }

    [Fact(DisplayName = Prefix + "DeployAsync: Should honor prerequisites declared by planned children")]
    public async Task DeployAsync_WithChildPrerequisite_ShouldOrderTheEntirePlan()
    {
        var log = new List<string>();
        var dependency = new TestResource("dependency");
        var child = new TestResource("child", TestResource.Children);
        child.Bind(new ResourceBinding(dependency));
        var owners = new RecordingProvider(TestResource.Owners, log)
        {
            Plan = resource => new ProviderResourcePlan { Children = resource.Name == "owner" ? [child] : [] }
        };
        await using var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(owners, new RecordingProvider(TestResource.Children, log))).Build();
        var model = new ResourceModelBuilder(_tenant).AddResource(new TestResource("owner")).AddResource(dependency).Build();

        (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>();

        log.Where(item => item.StartsWith("reconcile", StringComparison.Ordinal))
            .ShouldBe(["reconcile dependency", "reconcile child", "reconcile owner"]);
    }

    private static WebResource Web(string name) => new(name) { Properties = new WebResourceProperties { Program = new ProgramInfo { ProjectPath = "web.csproj" } } };
}
