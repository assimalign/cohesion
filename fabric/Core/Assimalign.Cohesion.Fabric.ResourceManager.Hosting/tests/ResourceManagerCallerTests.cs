using System;
using System.Collections.Generic;
using System.Text.Json;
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

    private static readonly TenantId _tenant = new("playground");
    private ResourceScope _scope;
    private static readonly ResourceId _storefront = ResourceId.GetWebAppId("storefront");
    private ResourceAddress Address => new(_scope, _storefront);

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check deploy on the application, then deploy")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WhenAllowed_ShouldCheckDeployOnApplication(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log, access) = CreateManager(granted: true);
        var caller = manager.AsCaller(Credential);

        // Act
        var result = (await caller.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>();

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.fabric/application/deploy", (object)_scope.GetPath())]);
        log.ShouldContain("reconcile storefront");
        result.Revision.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check read on the resource address, then read")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResourceAsync_WhenAllowed_ShouldCheckReadOnAddress(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, _, access) = CreateManager(granted: true);
        await manager.AsCaller("operator").DeployAsync(CreateModel());
        var caller = manager.AsCaller(Credential);

        access.Checks.Clear();

        // Act
        var resource = (await caller.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>();

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.web/app/read", (object)Address)]);
        resource.Resource.ShouldBeEquivalentTo((await manager.AsCaller("operator").GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource);
        resource.Revision.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check write on the resource address, then change")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WhenAllowed_ShouldCheckWriteOnAddress(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, _, access) = CreateManager(granted: true);
        var revision = (await manager.AsCaller("operator").DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        var caller = manager.AsCaller(Credential);

        access.Checks.Clear();

        // Act
        var outcome = (await caller.ChangeAsync(CorsChange(revision))).Value.ShouldBeOfType<ResourceChangeResult>();

        // Assert
        access.Checks.ShouldBe([(Credential, "cohesion.web/app/write", (object)Address)]);
        outcome.Diagnostics.ShouldNotContain(diagnostic => diagnostic.Severity == ResourceDiagnosticSeverity.Error);
        outcome.Revision.ShouldBe(revision + 1);
        ((WebResource)(await manager.AsCaller("operator").GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>().Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied deploy and apply nothing")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WhenDenied_ShouldRefuseAndApplyNothing(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log, _) = CreateManager(granted: false);
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = (await caller.DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceManagerError>();
        exception.Message.ShouldContain("'cohesion.fabric/application/deploy'");
        exception.Message.ShouldContain($"'{_scope.GetPath()}'");
        log.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should require a credential and refuse a foreign tenant before calling the access provider")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeployAsync_WithDeniedForeignTenant_ShouldCheckTenantBeforeAccess(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log, access) = CreateManager(granted: false);
        ResourceScope foreign = tenant ? new TenantId("other") : new ApplicationId(new TenantId("other"), "storefront");
        var caller = manager.AsCaller(Credential);

        // Act
        (await manager.DeployAsync(new ResourceModel(foreign, []))).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("credentialRequired");
        (await caller.DeployAsync(new ResourceModel(foreign, []))).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("tenantMismatch");
        (await caller.GetScopeAsync(foreign)).Value.ShouldBeOfType<ResourceManagerError>().Code.ShouldBe("deploymentMissing");

        // Assert
        access.Checks.ShouldBeEmpty();
        log.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied read")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetResourceAsync_WhenDenied_ShouldRefuse(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log, _) = CreateManager(granted: false);
        await manager.AsCaller("operator").DeployAsync(CreateModel());
        log.Clear();
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = (await caller.GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceManagerError>();
        exception.Message.ShouldContain("'cohesion.web/app/read'");
        exception.Message.ShouldContain($"'{Address}'");
        log.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied change and keep the stored resource")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAsync_WhenDenied_ShouldRefuseAndKeepResource(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, log, _) = CreateManager(granted: false);
        var revision = (await manager.AsCaller("operator").DeployAsync(CreateModel())).Value.ShouldBeOfType<ResourceDeployResult>().Revision;
        var before = (await manager.AsCaller("operator").GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>();
        log.Clear();
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = (await caller.ChangeAsync(CorsChange(revision))).Value.ShouldBeOfType<ResourceManagerError>();
        exception.Message.ShouldContain("'cohesion.web/app/write'");
        exception.Message.ShouldContain($"'{Address}'");
        log.ShouldBeEmpty();
        var after = (await manager.AsCaller("operator").GetResourceAsync(Address)).Value.ShouldBeOfType<ResourceReadResult>();
        after.Resource.ShouldBeEquivalentTo(before.Resource);
        after.Revision.ShouldBe(before.Revision);
        ((WebResource)after.Resource).Properties!.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should check the action on the resource address, then invoke it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeActionAsync_WhenAllowed_ShouldCheckActionOnAddress(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, provider, access, address) = await CreateActionManager(granted: true);
        var caller = manager.AsCaller(Credential);

        // Act
        var result = await caller.InvokeActionAsync(address, ActionProvider.Verb, JsonElement.Parse("\"now\""), 1);

        // Assert
        access.Checks.ShouldBe([(Credential, $"{TestResource.Owners.Value}/actions/{ActionProvider.Verb}",
            (object)address)]);
        result.Value.ShouldBeOfType<ResourceReadResult>().Resource.Metadata["result"].ShouldBe("restart now");
        provider.Invoked.ShouldHaveSingleItem().Credential.ShouldBe(Credential);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse a denied action and invoke nothing")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeActionAsync_WhenDenied_ShouldRefuseAndInvokeNothing(bool tenant)
    {
        _scope = tenant ? _tenant : new ApplicationId(_tenant, "storefront");
        // Arrange
        var (manager, provider, _, address) = await CreateActionManager(granted: false);
        var caller = manager.AsCaller(Credential);

        // Act & Assert
        var exception = (await caller.InvokeActionAsync(address, ActionProvider.Verb, JsonElement.Parse("\"now\""), 1)).Value.ShouldBeOfType<ResourceManagerError>();
        exception.Message.ShouldContain($"'{TestResource.Owners.Value}/actions/{ActionProvider.Verb}'");
        exception.Message.ShouldContain($"'{address}'");
        provider.Invoked.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.ResourceManager.Hosting] - AsCaller: Should refuse when no access provider was added")]
    public void AsCaller_WithoutAccessProvider_ShouldThrow()
    {
        // Arrange
        var manager = ResourceManagerApplication.CreateBuilder()
            .UseTenant(_tenant.Name)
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
        var builder = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name).AddAccessProvider(new TestAccessProvider(granted: true));

        // Act & Assert
        Should.Throw<InvalidOperationException>(() => builder.AddAccessProvider(new TestAccessProvider(granted: true)));
    }

    private static (ResourceManagerApplication Manager, List<string> Log, TestAccessProvider Access) CreateManager(bool granted)
    {
        var log = new List<string>();
        var access = new TestAccessProvider(granted);
        var manager = ResourceManagerApplication.CreateBuilder()
            .UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(new RecordingProvider(ResourceCategory.WebApp, log)))
            .AddPatchContract<WebResourceProperties>(ResourceCategory.WebApp)
            .AddAccessProvider(access)
            .Build();
        return (manager, log, access);
    }

    private async Task<(ResourceManagerApplication Manager, ActionProvider Provider, TestAccessProvider Access, ResourceAddress Address)> CreateActionManager(bool granted)
    {
        var provider = new ActionProvider();
        var access = new TestAccessProvider(granted);
        var manager = ResourceManagerApplication.CreateBuilder().UseTenant(_tenant.Name)
            .AddPlatform(new TestPlatform(provider)).AddAccessProvider(access)
            .UsePipeline(pipeline => provider.Register(pipeline)).Build();
        var resource = new TestResource("owner");
        (await manager.AsCaller("operator").DeployAsync(new ResourceModelBuilder(_scope).AddResource(resource).Build()))
            .Value.ShouldBeOfType<ResourceDeployResult>().Revision.ShouldBe(1);
        access.Checks.Clear();
        return (manager, provider, access, new ResourceAddress(_scope, resource.Id));
    }

    private ResourceChangeRequest CorsChange(long revision)
        => new(Address, revision, new ResourcePatchDocument([new("cors", new WebCorsProperties { AllowedOrigins = { OverrideOrigin } })]));

    private ResourceModel CreateModel()
    {
        var storefront = new WebResource("storefront");
        storefront.Properties!.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        storefront.Properties!.Cors.AllowedOrigins.Add(OriginalOrigin);
        return new ResourceModelBuilder(_scope).AddResource(storefront).Build();
    }
}
