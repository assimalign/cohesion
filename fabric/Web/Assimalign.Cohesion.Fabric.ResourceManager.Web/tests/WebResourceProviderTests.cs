using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Web;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Web.Tests;

/// <summary>
/// Verifies what the Web provider plans for a Web resource and what it reports when it reconciles and releases one.
/// </summary>
public sealed class WebResourceProviderTests
{
    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should carry the published program image onto the workload source")]
    [InlineData("web/Storefront.csproj", "Storefront")]
    [InlineData(null, null)]
    public async Task PlanAsync_WithImage_ShouldCarryItOntoTheWorkload(string? project, string? assembly)
    {
        const string image = "registry.example/storefront:1";
        var web = new WebResource("storefront")
        {
            Properties = new WebResourceProperties { Program = new ProgramInfo { ProjectPath = project, AssemblyName = assembly, Image = image } },
        };
        var validation = new ResourceValidationContext();
        var model = new ResourceModelBuilder(new ApplicationId(new TenantId("local"), "storefront")).AddResource(web).Build();
        await model.Definitions[0].Resource.ValidateAsync(validation);
        validation.Diagnostics.ShouldBeEmpty();

        var plan = await new WebResourceProvider().PlanAsync(web);
        var workload = plan.Children.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResource>();
        workload.Properties!.Program.ShouldBe(web.Properties!.Program);
        workload.Properties!.Program.ShouldNotBeSameAs(web.Properties!.Program);
        workload.Source.Program.ShouldBe(assembly);
        workload.Source.Image.ShouldBe(image);
    }

    private const string url = "http://storefront:8080";

    private static readonly ApplicationId _application = new(new TenantId("contoso"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - Category: Should serve the Web application category")]
    public void Category_OfTheProvider_ShouldBeWebApp()
    {
        // Arrange
        var provider = new WebResourceProvider();

        // Act
        var category = provider.Category;

        // Assert
        category.ShouldBe(ResourceCategory.WebApp);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should plan one program workload named after the Web resource")]
    public async Task PlanAsync_WithProgram_ShouldPlanOneWorkloadNamedAfterTheResource()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");

        // Act
        var plan = await provider.PlanAsync(web);

        // Assert
        var workload = plan.Children.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResource>();
        workload.Name.ShouldBe(web.Name);
        workload.Id.ShouldBe(ResourceId.GetWorkloadId("storefront"));
        workload.Properties!.Image.ShouldBeNull();
        workload.Properties!.Identity.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should give the workload a copy of the Web resource's program")]
    public async Task PlanAsync_WithProgram_ShouldCopyTheProgram()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");

        // Act
        var plan = await provider.PlanAsync(web);

        // Assert
        var program = plan.Children.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResource>().Properties!.Program;
        program.ShouldNotBeNull();
        program.ShouldNotBeSameAs(web.Properties!.Program);
        program.ProjectPath.ShouldBe("web/Storefront.csproj");
        program.AssemblyName.ShouldBe("Storefront");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should open the workload's http port on 8080")]
    public async Task PlanAsync_WithProgram_ShouldOpenTheHttpPort()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");

        // Act
        var plan = await provider.PlanAsync(web);

        // Assert
        var port = plan.Children.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResource>().Properties!.Ports.ShouldHaveSingleItem();
        port.Name.ShouldBe("http");
        port.Number.ShouldBe(8080);
        port.Protocol.ShouldBe(WorkloadPortProtocol.Tcp);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should run the workload as the Web resource's attached identity")]
    public async Task PlanAsync_WithAttachedIdentity_ShouldRunTheWorkloadAsTheIdentity()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var identity = web.WithIdentity("storefront-runtime");

        // Act
        var plan = await provider.PlanAsync(web);

        // Assert
        var workload = plan.Children.ShouldHaveSingleItem().ShouldBeOfType<WorkloadResource>();
        workload.Properties!.Identity.ShouldBe(identity.Id);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should refuse a null resource")]
    public void PlanAsync_WithNullResource_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();

        // Act
        var exception = Should.Throw<ArgumentNullException>(() => { _ = provider.PlanAsync(null!); });

        // Assert
        exception.ParamName.ShouldBe("resource");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should refuse a resource that is not a Web resource, naming it")]
    public void PlanAsync_WithOtherResource_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var other = new TestResource("other");

        // Act
        var exception = Should.Throw<ArgumentException>(() => { _ = provider.PlanAsync(other); });

        // Assert
        exception.ParamName.ShouldBe("resource");
        exception.Message.ShouldContain(other.Id.Value, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should refuse a Web resource that names no project, naming it")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void PlanAsync_WithoutProjectPath_ShouldThrow(string? projectPath)
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = new WebResource("storefront");
        web.Properties!.Program = new ProgramInfo { ProjectPath = projectPath, AssemblyName = "Storefront" };

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => { _ = provider.PlanAsync(web); });

        // Assert
        exception.Message.ShouldContain(web.Id.Value, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - PlanAsync: Should stop when the plan is cancelled")]
    public void PlanAsync_WithCancelledToken_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        var plan = () => { _ = provider.PlanAsync(web, cancellation.Token); };

        // Assert
        Should.Throw<OperationCanceledException>(plan);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReconcileAsync: Should publish its workload's URL as its own and report ready")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileAsync_WithWorkloadUrl_ShouldPublishItAsItsOwn(bool applicationScoped)
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var plan = await provider.PlanAsync(web);
        ResourceScope scope = applicationScoped ? _application : _application.Tenant;
        var context = Context(web, plan, scope, (Output(scope, plan.Children[0].Id, "url"), url));

        // Act
        var result = await provider.ReconcileAsync(context);

        // Assert
        result.State.ShouldBe(ProviderResourceReconcileState.Ready);
        result.Diagnostics.ShouldBeEmpty();
        result.Outputs.Count.ShouldBe(1);
        result.Outputs["url"].ShouldBe(url);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReconcileAsync: Should publish no URL when its workload published none")]
    public async Task ReconcileAsync_WithoutWorkloadUrl_ShouldPublishNoUrl()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var plan = await provider.PlanAsync(web);
        var context = Context(web, plan, (Output(_application, plan.Children[0].Id, "address"), url));

        // Act
        var result = await provider.ReconcileAsync(context);

        // Assert
        result.Outputs.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReconcileAsync: Should ignore the URL of a workload it did not plan")]
    public async Task ReconcileAsync_WithUrlOfAnotherWorkload_ShouldPublishNoUrl()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var plan = await provider.PlanAsync(web);
        var context = Context(web, plan, (Output(_application, ResourceId.GetWorkloadId("orders"), "url"), url));

        // Act
        var result = await provider.ReconcileAsync(context);

        // Assert
        result.Outputs.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReconcileAsync: Should ignore the URL of a workload with the same ID in another application")]
    public async Task ReconcileAsync_WithUrlOfAnotherApplication_ShouldPublishNoUrl()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var plan = await provider.PlanAsync(web);
        var otherApplication = new ApplicationId(new TenantId("contoso"), "catalog");
        var otherTenant = new ApplicationId(new TenantId("fabrikam"), "storefront");
        var context = Context(web, plan,
            (Output(otherApplication, plan.Children[0].Id, "url"), url),
            (Output(otherTenant, plan.Children[0].Id, "url"), url));

        // Act
        var result = await provider.ReconcileAsync(context);

        // Assert
        result.Outputs.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReconcileAsync: Should refuse a null context")]
    public void ReconcileAsync_WithNullContext_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();

        // Act
        var exception = Should.Throw<ArgumentNullException>(() => { _ = provider.ReconcileAsync(null!); });

        // Assert
        exception.ParamName.ShouldBe("context");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReconcileAsync: Should stop when the reconcile is cancelled")]
    public async Task ReconcileAsync_WithCancelledToken_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var context = Context(web, await provider.PlanAsync(web));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        var reconcile = () => { _ = provider.ReconcileAsync(context, cancellation.Token); };

        // Assert
        Should.Throw<OperationCanceledException>(reconcile);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReleaseAsync: Should report that the release finished")]
    public async Task ReleaseAsync_WithWebResource_ShouldReportFinished()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var context = Context(web, await provider.PlanAsync(web));

        // Act
        var finished = await provider.ReleaseAsync(context);

        // Assert
        finished.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReleaseAsync: Should refuse a null context")]
    public void ReleaseAsync_WithNullContext_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();

        // Act
        var exception = Should.Throw<ArgumentNullException>(() => { _ = provider.ReleaseAsync(null!); });

        // Assert
        exception.ParamName.ShouldBe("context");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReleaseAsync: Should stop when the release is cancelled")]
    public async Task ReleaseAsync_WithCancelledToken_ShouldThrow()
    {
        // Arrange
        var provider = new WebResourceProvider();
        var web = Web("storefront");
        var context = Context(web, await provider.PlanAsync(web));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        var release = () => { _ = provider.ReleaseAsync(context, cancellation.Token); };

        // Assert
        Should.Throw<OperationCanceledException>(release);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Web] - ReleaseAsync: Should confirm an absent Web resource on every retry")]
    public async Task ReleaseAsync_WithAbsentWebResource_ShouldSucceedOnEveryRetry()
    {
        var provider = new WebResourceProvider();
        var resource = Web("missing");
        var context = Context(resource, await provider.PlanAsync(resource));

        (await provider.ReleaseAsync(context)).ShouldBeTrue();
        (await provider.ReleaseAsync(context)).ShouldBeTrue();
    }

    private static WebResource Web(ResourceName name)
    {
        var web = new WebResource(name);
        web.Properties!.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj", AssemblyName = "Storefront" };
        return web;
    }

    private static ResourceOutputReference Output(ResourceScope scope, ResourceId resource, string name)
        => new(new ResourceAddress(scope, resource), name);

    private static ProviderResourceOperationContext Context(WebResource web, ProviderResourcePlan plan,
        params (ResourceOutputReference Reference, string Value)[] outputs)
        => Context(web, plan, _application, outputs);

    private static ProviderResourceOperationContext Context(WebResource web, ProviderResourcePlan plan, ResourceScope scope,
        params (ResourceOutputReference Reference, string Value)[] outputs)
    {
        var recorded = new Dictionary<ResourceOutputReference, string>();
        foreach (var output in outputs)
        {
            recorded[output.Reference] = output.Value;
        }

        return new ProviderResourceOperationContext
        {
            Address = new ResourceAddress(scope, web.Id),
            Resource = web,
            Plan = plan,
            Outputs = recorded,
        };
    }
}
