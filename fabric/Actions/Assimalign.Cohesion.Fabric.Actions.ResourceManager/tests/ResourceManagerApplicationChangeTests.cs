using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Actions;
using Assimalign.Cohesion.Fabric.ResourceManager;
using Assimalign.Cohesion.Fabric.Web;

namespace Assimalign.Cohesion.Fabric.Actions.ResourceManager.Tests;

public sealed class ResourceManagerApplicationChangeTests
{
    private const string OriginalOrigin = "https://app.example.test";
    private const string OverrideOrigin = "https://override.example.test";

    private static readonly Fabric.ApplicationId _application = new(new TenantId("playground"), "storefront");
    private static readonly ResourceId _storefront = ResourceId.GetWebAppId("storefront");
    private static readonly Uri _upstream = new("https://catalog.example.test");

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should store the changed cors until the next deploy")]
    public async Task ChangeAsync_WithCors_ShouldStoreChangeUntilRedeploy()
    {
        // Arrange
        var model = CreateModel();
        var publication = ApplicationActionManifest.Create(model);
        var deployment = CreateDeployment();
        var revision = deployment.Deploy(publication);

        // Act
        var outcome = await deployment.ChangeAsync(CorsChange(revision, OverrideOrigin));

        // Assert
        outcome.HasError.ShouldBeFalse();
        var changed = (WebResource)deployment.GetResource(_storefront);
        changed.Properties.Cors.AllowedOrigins.ShouldBe([OverrideOrigin]);
        changed.Properties.Program.ProjectPath.ShouldBe("web/Storefront.csproj");
        changed.Properties.UpstreamUrl.ShouldBe(new ResourceValue<Uri>.Literal(_upstream));
        var declared = (WebResource)model.Definitions.Single().Resource;
        declared.Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);

        deployment.Deploy(publication);
        ((WebResource)deployment.GetResource(_storefront)).Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should report an invalid origin and keep the stored resource")]
    public async Task ChangeAsync_WithWildcardOrigin_ShouldReportErrorAndKeepResource()
    {
        // Arrange
        var deployment = CreateDeployment();
        var revision = deployment.Deploy(ApplicationActionManifest.Create(CreateModel()));
        var before = deployment.GetResource(_storefront);

        // Act
        var outcome = await deployment.ChangeAsync(CorsChange(revision, "https://*.example.test"));

        // Assert
        outcome.HasError.ShouldBeTrue();
        var diagnostic = outcome.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("WebCorsOriginInvalid");
        diagnostic.Path.ShouldBe("cors.allowedOrigins[0]");
        deployment.GetResource(_storefront).ShouldBeSameAs(before);
        ((WebResource)before).Properties.Cors.AllowedOrigins.ShouldBe([OriginalOrigin]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should refuse a property that is not writable")]
    public async Task ChangeAsync_WithProgram_ShouldThrowNotWritable()
    {
        // Arrange
        var deployment = CreateDeployment();
        var revision = deployment.Deploy(ApplicationActionManifest.Create(CreateModel()));
        var request = new ResourceChangeRequest(new ResourceAddress(_application, _storefront), revision,
            [new ResourcePropertyChange("program", new ProgramInfo { ProjectPath = "other.csproj" })]);

        // Act & Assert
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await deployment.ChangeAsync(request));
        exception.Message.ShouldContain("'program'");
        exception.Message.ShouldContain("is not writable");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should refuse a resource that does not allow state change")]
    public async Task ChangeAsync_WhenStateChangeNotAllowed_ShouldThrow()
    {
        // Arrange
        var deployment = CreateDeployment();
        var revision = deployment.Deploy(ApplicationActionManifest.Create(CreateModel(allowStateChange: false)));

        // Act & Assert
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await deployment.ChangeAsync(CorsChange(revision, OverrideOrigin)));
        exception.Message.ShouldContain("does not allow state change");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should refuse a change without a change authorizer")]
    public async Task ChangeAsync_WithoutChangeAuthorizer_ShouldThrowUnauthorized()
    {
        // Arrange
        var deployment = ResourceManagerApplication.Create([], static _ => true);
        var revision = deployment.Deploy(ApplicationActionManifest.Create(CreateModel()));

        // Act & Assert
        await Should.ThrowAsync<UnauthorizedAccessException>(
            async () => await deployment.ChangeAsync(CorsChange(revision, OverrideOrigin)));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should refuse a stale revision")]
    public async Task ChangeAsync_WithStaleRevision_ShouldThrow()
    {
        // Arrange
        var deployment = CreateDeployment();
        var publication = ApplicationActionManifest.Create(CreateModel());
        var stale = deployment.Deploy(publication);
        deployment.Deploy(publication);

        // Act & Assert
        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await deployment.ChangeAsync(CorsChange(stale, OverrideOrigin)));
        exception.Message.ShouldContain("no longer current");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - ChangeAsync: Should apply two changes in a row, the second winning")]
    public async Task ChangeAsync_Twice_ShouldKeepSecondChange()
    {
        // Arrange
        var deployment = CreateDeployment();
        var revision = deployment.Deploy(ApplicationActionManifest.Create(CreateModel()));

        // Act
        var first = await deployment.ChangeAsync(CorsChange(revision, OverrideOrigin));
        var second = await deployment.ChangeAsync(CorsChange(revision, "https://second.example.test"));

        // Assert
        first.HasError.ShouldBeFalse();
        second.HasError.ShouldBeFalse();
        ((WebResource)deployment.GetResource(_storefront)).Properties.Cors.AllowedOrigins.ShouldBe(["https://second.example.test"]);
    }

    private static ResourceManagerApplication CreateDeployment()
        => ResourceManagerApplication.Create([], static _ => false, static _ => true);

    private static ResourceChangeRequest CorsChange(long revision, string origin)
        => new(new ResourceAddress(_application, _storefront), revision,
            [new ResourcePropertyChange("cors", new WebCorsProperties { AllowedOrigins = { origin } })]);

    private static ResourceModel CreateModel(bool allowStateChange = true)
    {
        var storefront = new WebResource("storefront") { AllowStateChange = allowStateChange };
        storefront.Properties.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        storefront.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(_upstream);
        storefront.Properties.Cors.AllowedOrigins.Add(OriginalOrigin);
        return new ResourceModelBuilder(_application).AddResource(storefront).Build();
    }
}
