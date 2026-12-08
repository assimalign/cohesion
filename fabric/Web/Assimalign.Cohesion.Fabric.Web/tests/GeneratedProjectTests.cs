using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Web.Tests;

/// <summary>
/// Verifies the project type the build generates under <c>Projects</c> for the program project this test
/// project references, <c>Assimalign.Cohesion.Fabric.Web.StorefrontFixture</c>.
/// </summary>
public sealed class GeneratedProjectTests
{
    private static readonly ApplicationId _application = new(new TenantId("contoso"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - Projects: Should carry the referenced project's path, relative to this project, and its assembly name")]
    public void Projects_ForAReferencedWebProject_ShouldCarryItsPathAndAssemblyName()
    {
        // Act
        string path = Projects.Assimalign_Cohesion_Fabric_Web_StorefrontFixture.Path;
        string? assemblyName = Projects.Assimalign_Cohesion_Fabric_Web_StorefrontFixture.AssemblyName;

        // Assert
        path.ShouldBe("../fixtures/Assimalign.Cohesion.Fabric.Web.StorefrontFixture/Assimalign.Cohesion.Fabric.Web.StorefrontFixture.csproj");
        assemblyName.ShouldBe("Contoso.Storefront");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - Projects: Should declare a Web resource that runs the referenced project")]
    public void AddProject_WithAGeneratedProjectType_ShouldDeclareAWebResourceThatRunsIt()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_application);
        builder.Web.AddProject<Projects.Assimalign_Cohesion_Fabric_Web_StorefrontFixture>("storefront", (_, _) => { });

        // Act
        var model = builder.Build();

        // Assert
        var web = model.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<WebResource>();
        web.Properties.Program.ProjectPath.ShouldBe(Projects.Assimalign_Cohesion_Fabric_Web_StorefrontFixture.Path);
        web.Properties.Program.AssemblyName.ShouldBe("Contoso.Storefront");
    }
}
