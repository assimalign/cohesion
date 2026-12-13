using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests.TestObjects;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Tests;

public sealed class ResourceManagerCallerTests
{
    private const string Credential = "caller-token";
    private const string OriginalOrigin = "https://app.example.test";
    private const string OverrideOrigin = "https://override.example.test";

    private static readonly ApplicationId _application = new(new TenantId("playground"), "storefront");
    private static readonly ResourceId _storefront = ResourceId.GetWebAppId("storefront");
    private static readonly ResourceAddress _address = new(_application, _storefront);

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check deploy on the application, then deploy")]
    public async Task DeployAsync_WhenAllowed_ShouldCheckDeployOnApplication()
    {
        // Arrange
        var (manager, log, access) = CreateManager(granted: true);
        var caller = manager.AsCaller(Credential);

        // Act
        var result = await caller.DeployAsync(CreateModel());

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.fabric/application/deploy", (object)_application)]);
        log.ShouldContain("reconcile storefront");
        result.Revision.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check read on the resource address, then read")]
    public async Task GetResourceAsync_WhenAllowed_ShouldCheckReadOnAddress()
    {
        // Arrange
        var (manager, _, access) = CreateManager(granted: true);
        await manager.DeployAsync(CreateModel());
        var caller = manager.AsCaller(Credential);

        // Act
        var resource = await caller.GetResourceAsync(_address);

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.web/app/read", (object)_address)]);
        resource.Resource.ShouldBeSameAs((await manager.GetResourceAsync(_address)).Resource);
        resource.Revision.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check write on the resource address, then change")]
    public async Task ChangeAsync_WhenAllowed_ShouldCheckWriteOnAddress()
    {
        // Arrange
        var (manager, _, access) = CreateManager(granted: true);
        var revision = (await manager.DeployAsync(CreateModel())).Revision;
        var caller = manager.AsCaller(Credential);

        // Act
        var outcome = await caller.ChangeAsync(CorsChange(revision));

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.web/app/write", (object)_address)]);
        outcome.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        outcome.Revision.ShouldBe(revision + 1);
        ((WebResource)(await manager.GetResourceAsync(_address)).Resource).Properties.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied deploy and apply nothing")]
    public async Task DeployAsync_WhenDenied_ShouldThrowAndApplyNothing()
    {
        // Arrange
        var (manager, log, _) = CreateManager(granted: false);
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = await Should.ThrowAsync<UnauthorizedAccessException>(async () => await caller.DeployAsync(CreateModel()));
        exception.Message.ShouldContain("'cohesion.fabric/application/deploy'");
        exception.Message.ShouldContain($"'{_application}'");
        log.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check access before rejecting a foreign tenant")]
    public async Task DeployAsync_WithDeniedForeignTenant_ShouldCheckAccessFirst()
    {
        // Arrange
        var (manager, log, access) = CreateManager(granted: false);
        var foreign = new ApplicationId(new TenantId("other"), _application.Name);
        var caller = manager.AsCaller(Credential);

        // Act
        await Should.ThrowAsync<UnauthorizedAccessException>(async () => await caller.DeployAsync(new ResourceModel(foreign, [])));

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.fabric/application/deploy", (object)foreign)]);
        log.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied read")]
    public async Task GetResourceAsync_WhenDenied_ShouldThrow()
    {
        // Arrange
        var (manager, log, _) = CreateManager(granted: false);
        await manager.DeployAsync(CreateModel());
        log.Clear();
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = await Should.ThrowAsync<UnauthorizedAccessException>(async () => await caller.GetResourceAsync(_address));
        exception.Message.ShouldContain("'cohesion.web/app/read'");
        exception.Message.ShouldContain($"'{_address}'");
        log.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied change and keep the stored resource")]
    public async Task ChangeAsync_WhenDenied_ShouldThrowAndKeepResource()
    {
        // Arrange
        var (manager, log, _) = CreateManager(granted: false);
        var revision = (await manager.DeployAsync(CreateModel())).Revision;
        var before = await manager.GetResourceAsync(_address);
        log.Clear();
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = await Should.ThrowAsync<UnauthorizedAccessException>(async () => await caller.ChangeAsync(CorsChange(revision)));
        exception.Message.ShouldContain("'cohesion.web/app/write'");
        exception.Message.ShouldContain($"'{_address}'");
        log.ShouldBeEmpty();
        var after = await manager.GetResourceAsync(_address);
        after.Resource.ShouldBeSameAs(before.Resource);
        after.Revision.ShouldBe(before.Revision);
        ((WebResource)after.Resource).Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check the action on the resource address, then invoke it")]
    public async Task InvokeActionAsync_WhenAllowed_ShouldCheckActionOnAddress()
    {
        // Arrange
        var (manager, provider, access, request) = await CreateActionManager(granted: true);
        var caller = manager.AsCaller(Credential);

        // Act
        var result = await caller.InvokeActionAsync(request);

        // Assert
        access.Checks.ShouldBe([(Credential, $"{TestResource.Owners.Value}/actions/{ActionProvider.Verb}",
            (object)new ResourceAddress(_application, request.Resource))]);
        result.Value.ShouldBeOfType<ResourceActionResult>().Output.ShouldBe("restart now");
        provider.Invoked.ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied action and invoke nothing")]
    public async Task InvokeActionAsync_WhenDenied_ShouldThrowAndInvokeNothing()
    {
        // Arrange
        var (manager, provider, _, request) = await CreateActionManager(granted: false);
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = await Should.ThrowAsync<UnauthorizedAccessException>(async () => await caller.InvokeActionAsync(request));
        exception.Message.ShouldContain($"'{TestResource.Owners.Value}/actions/{ActionProvider.Verb}'");
        exception.Message.ShouldContain($"'{new ResourceAddress(_application, request.Resource)}'");
        provider.Invoked.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse when no access provider was added")]
    public void AsCaller_WithoutAccessProvider_ShouldThrow()
    {
        // Arrange
        var manager = ResourceManagerBuilder.Create()
            .UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(ResourceCategory.WebApp, [])))
            .Build();

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => manager.AsCaller(Credential)).Message.ShouldContain("AddAccessProvider");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse an empty credential")]
    [InlineData("")]
    [InlineData("   ")]
    public void AsCaller_WithEmptyCredential_ShouldThrow(string credential)
    {
        // Arrange
        var (manager, _, _) = CreateManager(granted: true);

        // Act & Assert
        Should.Throw<ArgumentException>(() => manager.AsCaller(credential));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AddAccessProvider: Should refuse a second access provider")]
    public void AddAccessProvider_Twice_ShouldThrow()
    {
        // Arrange
        var builder = ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddAccessProvider(new TestAccessProvider(granted: true));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.AddAccessProvider(new TestAccessProvider(granted: true)));
    }

    private static (ResourceManagerHost Manager, List<string> Log, TestAccessProvider Access) CreateManager(bool granted)
    {
        var log = new List<string>();
        var access = new TestAccessProvider(granted);
        var manager = ResourceManagerBuilder.Create()
            .UseTenant(_application.Tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(ResourceCategory.WebApp, log)))
            .AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp)
            .AddAccessProvider(access)
            .Build();
        return (manager, log, access);
    }

    private static async Task<(ResourceManagerHost Manager, ActionProvider Provider, TestAccessProvider Access, ResourceActionRequest Request)> CreateActionManager(bool granted)
    {
        var provider = new ActionProvider();
        var access = new TestAccessProvider(granted);
        var manager = ResourceManagerBuilder.Create().UseTenant(_application.Tenant.Name).AddPlatform(new TestPlatform(provider)).AddAccessProvider(access).Build();
        var resource = new TestResource("owner");
        var deployed = await manager.DeployAsync(new ResourceModelBuilder(_application).AddResource(resource).Build());
        return (manager, provider, access, new ResourceActionRequest(_application.Tenant, _application, resource.Id, deployed.Revision, ActionProvider.Verb, "now"));
    }

    private static ResourceChangeRequest CorsChange(long revision)
        => new(_address, revision, new ResourcePatchDocument([new("cors", new WebCorsProperties { AllowedOrigins = { OverrideOrigin } })]));

    private static ResourceModel CreateModel()
    {
        var storefront = new WebResource("storefront");
        storefront.Properties.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        storefront.Properties.Cors.AllowedOrigins.Add(OriginalOrigin);
        return new ResourceModelBuilder(_application).AddResource(storefront).Build();
    }
}
