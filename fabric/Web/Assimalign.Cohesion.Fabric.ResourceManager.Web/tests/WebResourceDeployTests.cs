using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.Hosting;
using Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Web;
using Assimalign.Cohesion.Fabric.Workloads;

using Shouldly;
using Xunit;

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
        var result = await manager.DeployAsync(Model(web));

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        result.Revision.ShouldBe(1);
        var workload = workloads.Reconciled.ShouldHaveSingleItem().Resource.ShouldBeOfType<WorkloadResource>();
        workload.Name.ShouldBe(web.Name);
        workload.Properties.Program.ShouldNotBeNull().ProjectPath.ShouldBe("web/Storefront.csproj");
        log.ShouldBe([
            $"plan {ResourceId.GetWorkloadId("storefront")}",
            $"plan {TestResource.Observers}/observer",
            $"reconcile {ResourceId.GetWorkloadId("storefront")}",
            $"reconcile {TestResource.Observers}/observer"]);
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
        var own = new ResourceOutputReference(_application.Tenant.Name, _application.Name, web.Id, "url");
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
        var result = await manager.DeployAsync(new ResourceModelBuilder(_application).Build());

        // Assert
        result.Diagnostics.ShouldBeEmpty();
        log.ShouldContain($"release {ResourceId.GetWorkloadId("storefront")}");
        log.Count(entry => entry.StartsWith("reconcile ", StringComparison.Ordinal)).ShouldBe(0);
    }

    private static RecordingProvider WorkloadProvider(List<string> log) => new(ResourceCategory.Workload, log)
    {
        Reconcile = static _ => new ResourceReconcileResult
        {
            State = ResourceReconcileState.Ready,
            Outputs = new Dictionary<string, string> { ["url"] = url },
        },
    };

    private static ResourceManagerHost Build(RecordingProvider workloads, RecordingProvider observers)
        => ResourceManagerBuilder.Create()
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
        web.Properties.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj", AssemblyName = "Storefront" };
        return web;
    }
}
