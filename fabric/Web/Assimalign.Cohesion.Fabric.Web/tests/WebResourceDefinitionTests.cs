using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Web.Tests;

public sealed class WebResourceDefinitionTests
{
    private static readonly ApplicationId _application = new(new TenantId("tenant"), "app");

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - WebResourceDefinition: Should report a Web resource that names no project")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task ValidateAsync_WithoutProjectPath_ShouldReportProjectPathMissing(string? projectPath)
    {
        // Arrange
        var web = new WebResource("storefront");
        web.Properties.Program = new ProgramInfo { ProjectPath = projectPath, AssemblyName = "Storefront" };

        // Act
        var context = await ValidateAsync(web);

        // Assert
        var diagnostic = context.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe("WebProjectPathMissing");
        diagnostic.Path.ShouldBe("program.projectPath");
        diagnostic.Message.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - WebResourceDefinition: Should accept a Web resource with a project and a concrete origin")]
    public async Task ValidateAsync_WithProjectPathAndConcreteOrigin_ShouldReportNothing()
    {
        // Arrange
        var web = new WebResource("storefront");
        web.Properties.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        web.Properties.Cors.AllowedOrigins.Add("https://shop.example.com");

        // Act
        var context = await ValidateAsync(web);

        // Assert
        context.Diagnostics.ShouldBeEmpty();
        context.HasError.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - WebResourceDefinition: Should report each origin that is not concrete, by index")]
    public async Task ValidateAsync_WithOriginThatIsNotConcrete_ShouldReportCorsOriginInvalid()
    {
        // Arrange
        var web = new WebResource("storefront");
        web.Properties.Program = new ProgramInfo { ProjectPath = "web/Storefront.csproj" };
        web.Properties.Cors.AllowedOrigins.Add("https://shop.example.com");
        web.Properties.Cors.AllowedOrigins.Add("https://*.example.com");

        // Act
        var context = await ValidateAsync(web);

        // Assert
        var diagnostic = context.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Severity.ShouldBe(ResourceDiagnosticSeverity.Error);
        diagnostic.Code.ShouldBe("WebCorsOriginInvalid");
        diagnostic.Path.ShouldBe("cors.allowedOrigins[1]");
    }

    private static async Task<ResourceValidationContext> ValidateAsync(WebResource web)
    {
        var definition = new ResourceModelBuilder(_application).AddResource(web).Build().Definitions.ShouldHaveSingleItem()
            .ShouldBeOfType<WebResourceDefinition>();
        var context = new ResourceValidationContext();
        await definition.ValidateAsync(context);
        return context;
    }
}
