using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Web;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests;

/// <summary>
/// Verifies the Web provider inside a resource manager, beside the workload provider that runs what it plans.
/// </summary>
public sealed class WebResourceDeployTests
{
    private const string url = "http://storefront:8080";

    private static readonly ApplicationId _application = new(new TenantId("contoso"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - DeployAsync: Should hand the planned workload to the workload provider before the Web resource is done")]
    public async Task DeployAsync_WithWebResource_ShouldRunItsWorkloadThroughTheWorkloadProvider()
    {
        // Arrange
        var log = new List<string>();
        var workloads = WorkloadProvider(log);
        var observers = new RecordingProvider(TestResource.Observers, log);
        var manager = Build(workloads, observers);
        var web = Web("storefront");

        // Act
        var result = (await manager.DeployAsync(Model(web))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        var workload = workloads.Reconciled.ShouldHaveSingleItem().Resource.ShouldBeOfType<WorkloadResource>();
        workload.Name.ShouldBe(web.Name);
        workload.Properties!.Program.ShouldNotBeNull().ProjectPath.ShouldBe("web/Storefront.csproj");
        log.ShouldBe([
            $"plan {ResourceId.GetWorkloadId("storefront")}",
            $"plan {TestResource.Observers}/observer",
            $"reconcile {ResourceId.GetWorkloadId("storefront")}",
            $"reconcile {TestResource.Observers}/observer"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - DeployAsync: Should store metadata without changing the planned workload")]
    public async Task DeployAsync_WithOnlyMetadataChanged_ShouldKeepWorkloadPlan()
    {
        // Arrange
        var log = new List<string>();
        var workloads = WorkloadProvider(log);
        var manager = Build(workloads, new RecordingProvider(TestResource.Observers, log));
        var web = Web("storefront");
        web.Metadata["owner"] = "payments";
        var address = new ResourceAddress(_application, web.Id);
        var first = (await manager.DeployAsync(Model(web))).Value.ShouldBeOfType<ResourceDeployResult>();
        (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["owner"].ShouldBe("payments");

        // Act
        var updated = Web(web.Name);
        updated.Metadata["owner"] = "billing";
        var second = (await manager.DeployAsync(Model(updated))).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        first.Diagnostics.ShouldBeEmpty();
        second.Diagnostics.ShouldBeEmpty();
        (await manager.GetResourceAsync(address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["owner"].ShouldBe("billing");
        workloads.Reconciled.Count.ShouldBe(2);
        var before = workloads.Reconciled[0];
        var after = workloads.Reconciled[1];
        after.Plan.ShouldBe(before.Plan);
        after.Address.ShouldBe(before.Address);
        var beforeWorkload = before.Resource.ShouldBeOfType<WorkloadResource>();
        var afterWorkload = after.Resource.ShouldBeOfType<WorkloadResource>();
        afterWorkload.Properties!.Program.ShouldBe(beforeWorkload.Properties!.Program);
        afterWorkload.Properties!.Ports.ShouldBe(beforeWorkload.Properties!.Ports);
        afterWorkload.Properties!.Identity.ShouldBe(beforeWorkload.Properties!.Identity);
        afterWorkload.Metadata.ShouldBeEmpty();
        log.ShouldNotContain(entry => entry.StartsWith("release ", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - DeployAsync: Should publish the workload's URL as the Web resource's own")]
    public async Task DeployAsync_WithWebResource_ShouldPublishTheWorkloadUrlAsItsOwn()
    {
        // Arrange
        var log = new List<string>();
        var observers = new RecordingProvider(TestResource.Observers, log);
        var manager = Build(WorkloadProvider(log), observers);
        var web = Web("storefront");

        // Act
        await manager.DeployAsync(Model(web));

        // Assert
        var outputs = observers.Reconciled.ShouldHaveSingleItem().Outputs;
        var own = new ResourceOutputReference(new ResourceAddress(_application, web.Id), "url");
        outputs.ShouldContainKey(own);
        outputs[own].ShouldBe(url);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - DeployAsync: Should release the workload of a Web resource the model no longer declares")]
    public async Task DeployAsync_AfterTheWebResourceIsRemoved_ShouldReleaseItsWorkload()
    {
        // Arrange
        var log = new List<string>();
        var manager = Build(WorkloadProvider(log), new RecordingProvider(TestResource.Observers, log));
        await manager.DeployAsync(Model(Web("storefront")));
        log.Clear();

        // Act
        var result = (await manager.DeployAsync(new ResourceModelBuilder(_application).Build())).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        log.ShouldContain($"release {ResourceId.GetWorkloadId("storefront")}");
        log.Count(entry => entry.StartsWith("reconcile ", StringComparison.Ordinal)).ShouldBe(0);
    }

    private static RecordingProvider WorkloadProvider(List<string> log) => new(ResourceCategory.Workload, log)
    {
        Reconcile = static _ => new ProviderResourceReconcileResult
        {
            State = ProviderResourceReconcileState.Ready,
            Outputs = new Dictionary<string, string> { ["url"] = url },
        },
    };

    private static ResourceManagerApplication Build(RecordingProvider workloads, RecordingProvider observers)
        => ResourceManagerApplication.CreateBuilder()
            .UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(workloads, observers))
            .AddProvider(new WebResourceProvider())
            .Build();

    // The observer is declared after the Web resource and requires it, so its reconcile sees the outputs the Web
    // resource published.
    private static ResourceModel Model(WebResource web)
        => new ResourceModelBuilder(_application)
            .AddResource(web)
            .AddResource(context =>
            {
                context.Require(web.Id);
                return new TestResource("observer");
            })
            .Build();

    private static WebResource Web(ResourceName name)
    {
        var web = new WebResource(name);
        web.Properties!.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj", AssemblyName = "Storefront" };
        return web;
    }
}
