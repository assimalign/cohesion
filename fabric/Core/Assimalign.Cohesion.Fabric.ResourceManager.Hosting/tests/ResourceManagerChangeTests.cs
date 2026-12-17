using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerChangeTests
{
    private const string OriginalOrigin = "https://app.example.test";
    private const string OverrideOrigin = "https://override.example.test";

    private static readonly TenantId _tenant = new("playground");
    private ResourceScope _scope;
    private static readonly ResourceId _storefront = ResourceId.GetWebAppId("storefront");
    private ResourceAddress Address => new(_scope, _storefront);
    private static readonly Uri _upstream = new("https://catalog.example.test");

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should store the changed cors until the next deploy")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithCors_ShouldStoreChangeUntilRedeploy(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var model = CreateModel();
        var (manager, log) = CreateManager();
        var revision = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        log.Clear();

        // Act
        var outcome = (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceChangeResult>();

        // Assert
        outcome.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        log.ShouldBe(["plan storefront", "reconcile storefront"]);
        var changed = (WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource;
        changed.Properties!.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
        changed.Properties!.Program.ProjectPath.ShouldBe("web/Storefront.csproj");
        changed.Properties!.UpstreamUrl.ShouldBe(new ResourceValue<Uri>.Literal(_upstream));
        var declared = (WebResource)model.Definitions.Single().Resource;
        declared.Properties!.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);

        await manager.DeployAsync(model);
        ((WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should report an invalid origin and keep the stored resource")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithWildcardOrigin_ShouldReportErrorAndKeepResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        var before = (await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>();
        log.Clear();

        // Act
        var outcome = (await manager.ChangeAsync(CorsChange(revision, "https://*.example.test"))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        outcome.Diagnostics.ShouldContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        outcome.Revision.ShouldBe(revision);
        var diagnostic = outcome.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("WebCorsOriginInvalid");
        diagnostic.Path.ShouldBe("cors.allowedOrigins[0]");
        diagnostic.Resource.ShouldBe(_storefront);
        log.ShouldBeEmpty();
        (await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.ShouldBeEquivalentTo(before.Resource);
        ((WebResource)before.Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
        (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceChangeResult>().Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should replace an inherited writable property")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithProgram_ShouldStoreChange(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, _) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        var patch = new ResourcePatchDocument<WebResourceProperties>()
            .Replace(static properties => properties.Program, new ProgramInfo { ProjectPath = "other.csproj" });
        var request = new ResourceChangeRequest(Address, revision, patch);

        // Act
        var change = (await manager.ChangeAsync(request)).Value.ShouldBeOfType<ResourceChangeResult>();

        // Assert
        change.Revision.ShouldBe(revision + 1);
        change.Diagnostics.ShouldBeEmpty();
        var changed = (WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource;
        changed.Properties!.Program.ProjectPath.ShouldBe("other.csproj");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a stale revision")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithStaleRevision_ShouldRefuse(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, _) = CreateManager();
        var model = CreateModel();
        var stale = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        await manager.DeployAsync(model);

        // Act & Assert
        var exception = (await manager.ChangeAsync(CorsChange(stale, OverrideOrigin))).Value.ShouldBeOfType<ResourceManagerError>();
        exception.Message.ShouldContain("no longer current");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should apply a second change at the next revision")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_TwiceAtCurrentRevision_ShouldKeepSecondChange(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, _) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;

        // Act
        var first = (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceChangeResult>();
        var second = (await manager.ChangeAsync(CorsChange(revision + 1, "https://second.example.test"))).Value.ShouldBeOfType<ResourceChangeResult>();

        // Assert
        first.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        second.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        ((WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource).Properties!.Cors.AllowedOrigins.ShouldBe(["https://second.example.test"]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a second change at the original revision")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_TwiceAtSameRevision_ShouldRefuseSecondChange(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceChangeResult>().Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        log.Clear();

        // Act
        var exception = (await manager.ChangeAsync(CorsChange(revision, "https://second.example.test"))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        exception.Message.ShouldContain("no longer current");
        log.ShouldBeEmpty();
        ((WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a change to resource metadata")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithMetadata_ShouldRefuseNotWritable(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log) = CreateManager();
        var model = CreateModel();
        model.Definitions.Single().Resource.Metadata["owner"] = "payments";
        var revision = (await manager.DeployAsync(model)).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        var request = new ResourceChangeRequest(Address, revision, new ResourcePatchDocument([new("metadata", "billing")]));
        log.Clear();

        // Act
        var exception = (await manager.ChangeAsync(request)).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        exception.Message.ShouldContain("'metadata'");
        exception.Message.ShouldContain("is not writable");
        log.ShouldBeEmpty();
        (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceChangeResult>().Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        (await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["owner"].ShouldBe("payments");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should store nothing when the reconcile fails")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithFailedReconcile_ShouldKeepResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var log = new System.Collections.Generic.List<string>();
        var fail = false;
        var provider = new RecordingProvider(ResourceCategory.WebApp, log)
        {
            Reconcile = _ => new ProviderResourceReconcileResult { State = fail ? ProviderResourceReconcileState.Failed : ProviderResourceReconcileState.Ready },
        };
        var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).AddPlatform(new TestPlatform(provider))
            .AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp).Build();
        var revision = (await manager.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        var before = (await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>();
        fail = true;

        // Act
        var outcome = (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceManagerError>();

        // Assert
        outcome.Diagnostics.ShouldContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        outcome.Revision.ShouldBe(revision);
        var failed = outcome.Diagnostics.ShouldHaveSingleItem();
        failed.Code.ShouldBe("ReconcileFailed");
        failed.Resource.ShouldBe(_storefront);
        failed.Path.ShouldBeNull();
        (await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource.ShouldBeEquivalentTo(before.Resource);

        fail = false;
        var retry = (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Value.ShouldBeOfType<ResourceChangeResult>();
        retry.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        ((WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should wait for readiness before storing changed properties")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WithPendingReconcile_ShouldWaitBeforeStoringProperties(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        var clock = new ReadinessTimeProvider();
        var calls = 0;
        var provider = new RecordingProvider(ResourceCategory.WebApp, [])
        {
            Reconcile = _ => new ProviderResourceReconcileResult
            {
                State = ++calls == 2 ? ProviderResourceReconcileState.Pending : ProviderResourceReconcileState.Ready,
            },
        };
        await using var manager = ResourceManagerApplication.CreateBuilder(clock).UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp).Build();
        var revision = (await manager.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;

        var change = manager.ChangeAsync(CorsChange(revision, OverrideOrigin)).AsTask();
        change.IsCompleted.ShouldBeFalse();
        await clock.AdvanceToNextTimerAsync();
        var outcome = (await change).Value.ShouldBeOfType<ResourceChangeResult>();

        outcome.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        calls.ShouldBe(3);
        ((WebResource)(await manager.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    private static (ResourceManagerApplication Manager, System.Collections.Generic.List<string> Log) CreateManager()
    {
        var log = new System.Collections.Generic.List<string>();
        var manager = ResourceManagerApplication.CreateBuilder()
            .UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(ResourceCategory.WebApp, log)))
            .AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp)
            .Build();
        return (manager, log);
    }

    private ResourceChangeRequest CorsChange(long revision, string origin)
        => new(Address, revision, new ResourcePatchDocument([new("cors", new WebCorsProperties { AllowedOrigins = { origin } })]));

    private ResourceModel CreateModel()
    {
        var storefront = new WebResource("storefront");
        storefront.Properties!.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        storefront.Properties!.UpstreamUrl = new ResourceValue<Uri>.Literal(_upstream);
        storefront.Properties!.Cors.AllowedOrigins.Add(OriginalOrigin);
        return new ResourceModelBuilder(_scope).AddResource(storefront).Build();
    }
}
