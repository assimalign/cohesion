using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerChangeTests
{
    private const string OriginalOrigin = "https://app.example.test";
    private const string OverrideOrigin = "https://override.example.test";

    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");
    private static readonly ResourceId _storefront = ResourceId.GetWebAppId("storefront");
    private static readonly ResourceAddress _address = new(_application, _storefront);
    private static readonly Uri _upstream = new("https://catalog.example.test");

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should store the changed cors until the next deploy")]
    public async Task ChangeAsync_WithCors_ShouldStoreChangeUntilRedeploy()
    {
        // Arrange
        var model = CreateModel();
        var (manager, log) = CreateManager();
        var revision = (await manager.DeployAsync(model)).Revision;
        log.Clear();

        // Act
        var outcome = await manager.ChangeAsync(CorsChange(revision, OverrideOrigin));

        // Assert
        outcome.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        log.ShouldBe(["plan storefront", "reconcile storefront"]);
        var changed = (WebResource)(await manager.GetResourceAsync(_address)).Resource;
        changed.Properties.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
        changed.Properties.Program.ProjectPath.ShouldBe("web/Storefront.csproj");
        changed.Properties.UpstreamUrl.ShouldBe(new ResourceValue<Uri>.Literal(_upstream));
        var declared = (WebResource)model.Definitions.Single().Resource;
        declared.Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);

        await manager.DeployAsync(model);
        ((WebResource)(await manager.GetResourceAsync(_address)).Resource).Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should report an invalid origin and keep the stored resource")]
    public async Task ChangeAsync_WithWildcardOrigin_ShouldReportErrorAndKeepResource()
    {
        // Arrange
        var (manager, log) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Revision;
        var before = await manager.GetResourceAsync(_address);
        log.Clear();

        // Act
        var outcome = await manager.ChangeAsync(CorsChange(revision, "https://*.example.test"));

        // Assert
        outcome.Diagnostics.ShouldContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        outcome.Revision.ShouldBe(revision);
        var diagnostic = outcome.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("WebCorsOriginInvalid");
        diagnostic.Path.ShouldBe("cors.allowedOrigins[0]");
        diagnostic.Resource.ShouldBe(_storefront);
        log.ShouldBeEmpty();
        (await manager.GetResourceAsync(_address)).Resource.ShouldBeSameAs(before.Resource);
        ((WebResource)before.Resource).Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
        (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a property that is not writable")]
    public async Task ChangeAsync_WithProgram_ShouldThrowNotWritable()
    {
        // Arrange
        var (manager, _) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Revision;
        var request = new ResourceChangeRequest(_address, revision,
            [new ResourcePropertyChange("program", new ProgramInfo { ProjectPath = "other.csproj" })]);

        // Act & Assert
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await manager.ChangeAsync(request));
        exception.Message.ShouldContain("'program'");
        exception.Message.ShouldContain("is not writable");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a resource that does not allow state change")]
    public async Task ChangeAsync_WhenStateChangeNotAllowed_ShouldThrow()
    {
        // Arrange
        var (manager, _) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel(allowStateChange: false))).Revision;

        // Act & Assert
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await manager.ChangeAsync(CorsChange(revision, OverrideOrigin)));
        exception.Message.ShouldContain("does not allow state change");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a stale revision")]
    public async Task ChangeAsync_WithStaleRevision_ShouldThrow()
    {
        // Arrange
        var (manager, _) = CreateManager();
        var model = CreateModel();
        var stale = (await manager.DeployAsync(model)).Revision;
        await manager.DeployAsync(model);

        // Act & Assert
        var exception = await Should.ThrowAsync<ResourceRevisionConflictException>(
            async () => await manager.ChangeAsync(CorsChange(stale, OverrideOrigin)));
        exception.Message.ShouldContain("no longer current");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should apply a second change at the next revision")]
    public async Task ChangeAsync_TwiceAtCurrentRevision_ShouldKeepSecondChange()
    {
        // Arrange
        var (manager, _) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Revision;

        // Act
        var first = await manager.ChangeAsync(CorsChange(revision, OverrideOrigin));
        var second = await manager.ChangeAsync(CorsChange(revision + 1, "https://second.example.test"));

        // Assert
        first.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        second.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        ((WebResource)(await manager.GetResourceAsync(_address)).Resource).Properties.Cors.AllowedOrigins.ShouldBe(["https://second.example.test"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a second change at the original revision")]
    public async Task ChangeAsync_TwiceAtSameRevision_ShouldRefuseSecondChange()
    {
        // Arrange
        var (manager, log) = CreateManager();
        var revision = (await manager.DeployAsync(CreateModel())).Revision;
        (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        log.Clear();

        // Act
        var exception = await Should.ThrowAsync<ResourceRevisionConflictException>(
            async () => await manager.ChangeAsync(CorsChange(revision, "https://second.example.test")));

        // Assert
        exception.Message.ShouldContain("no longer current");
        log.ShouldBeEmpty();
        ((WebResource)(await manager.GetResourceAsync(_address)).Resource).Properties.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should refuse a change to resource metadata")]
    public async Task ChangeAsync_WithMetadata_ShouldThrowNotWritable()
    {
        // Arrange
        var (manager, log) = CreateManager();
        var model = CreateModel();
        model.Definitions.Single().Resource.Metadata["owner"] = "payments";
        var revision = (await manager.DeployAsync(model)).Revision;
        var request = new ResourceChangeRequest(_address, revision, [new ResourcePropertyChange("metadata", "billing")]);
        log.Clear();

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await manager.ChangeAsync(request));

        // Assert
        exception.Message.ShouldContain("'metadata'");
        exception.Message.ShouldContain("is not writable");
        log.ShouldBeEmpty();
        (await manager.ChangeAsync(CorsChange(revision, OverrideOrigin))).Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        (await manager.GetResourceAsync(_address)).Resource.Metadata["owner"].ShouldBe("payments");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should store nothing when the reconcile fails")]
    public async Task ChangeAsync_WithFailedReconcile_ShouldKeepResource()
    {
        // Arrange
        var log = new System.Collections.Generic.List<string>();
        var fail = false;
        var provider = new RecordingProvider(ResourceCategory.WebApp, log)
        {
            Reconcile = _ => new ResourceReconcileResult { State = fail ? ResourceReconcileState.Failed : ResourceReconcileState.Ready },
        };
        var manager = ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(provider)).Build();
        var revision = (await manager.DeployAsync(CreateModel())).Revision;
        var before = await manager.GetResourceAsync(_address);
        fail = true;

        // Act
        var outcome = await manager.ChangeAsync(CorsChange(revision, OverrideOrigin));

        // Assert
        outcome.Diagnostics.ShouldContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        outcome.Revision.ShouldBe(revision);
        var failed = outcome.Diagnostics.ShouldHaveSingleItem();
        failed.Code.ShouldBe("ReconcileFailed");
        failed.Resource.ShouldBe(_storefront);
        failed.Path.ShouldBeNull();
        (await manager.GetResourceAsync(_address)).Resource.ShouldBeSameAs(before.Resource);

        fail = false;
        var retry = await manager.ChangeAsync(CorsChange(revision, OverrideOrigin));
        retry.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        ((WebResource)(await manager.GetResourceAsync(_address)).Resource).Properties.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - ChangeAsync: Should wait for readiness before storing changed properties")]
    public async Task ChangeAsync_WithPendingReconcile_ShouldWaitBeforeStoringProperties()
    {
        var clock = new ReadinessTimeProvider();
        var calls = 0;
        var provider = new RecordingProvider(ResourceCategory.WebApp, [])
        {
            Reconcile = _ => new ResourceReconcileResult
            {
                State = ++calls == 2 ? ResourceReconcileState.Pending : ResourceReconcileState.Ready,
            },
        };
        await using var manager = ResourceManagerBuilder.Create(clock).UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(provider)).Build();
        var revision = (await manager.DeployAsync(CreateModel())).Revision;

        var change = manager.ChangeAsync(CorsChange(revision, OverrideOrigin)).AsTask();
        change.IsCompleted.ShouldBeFalse();
        await clock.AdvanceToNextTimerAsync();
        var outcome = await change;

        outcome.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        calls.ShouldBe(3);
        ((WebResource)(await manager.GetResourceAsync(_address)).Resource).Properties.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    private static (ResourceManagerHost Manager, System.Collections.Generic.List<string> Log) CreateManager()
    {
        var log = new System.Collections.Generic.List<string>();
        var manager = ResourceManagerBuilder.Create()
            .UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(ResourceCategory.WebApp, log)))
            .Build();
        return (manager, log);
    }

    private static ResourceChangeRequest CorsChange(long revision, string origin)
        => new(_address, revision, [new ResourcePropertyChange("cors", new WebCorsProperties { AllowedOrigins = { origin } })]);

    private static ResourceModel CreateModel(bool allowStateChange = true)
    {
        var storefront = new WebResource("storefront") { AllowStateChange = allowStateChange };
        storefront.Properties.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        storefront.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(_upstream);
        storefront.Properties.Cors.AllowedOrigins.Add(OriginalOrigin);
        return new ResourceModelBuilder(_application).AddResource(storefront).Build();
    }
}
