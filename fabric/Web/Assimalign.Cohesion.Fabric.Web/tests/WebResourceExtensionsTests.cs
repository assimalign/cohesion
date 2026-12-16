using System;

using Assimalign.Cohesion.Fabric.Web.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Web.Tests;

/// <summary>
/// Verifies the members the Web area adds to the model: its category, its resource ID helper, the <c>Web</c>
/// builder member and the reference to a Web resource's URL.
/// </summary>
public sealed class WebResourceExtensionsTests
{
    private static readonly ApplicationId _application = new(new TenantId("contoso"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceCategory: Should name the Web application category cohesion.web/app")]
    public void WebApp_ShouldBeTheWebAppCategory()
    {
        // Act
        var category = ResourceCategory.WebApp;

        // Assert
        category.Namespace.ShouldBe("cohesion.web");
        category.Type.ShouldBe("app");
        category.ShouldBe(ResourceCategory.WebApp);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ResourceId: Should give a Web application the ID its resource carries")]
    public void GetWebAppId_ShouldMatchTheResource()
    {
        // Arrange
        var web = new WebResource("storefront");

        // Act
        var id = ResourceId.GetWebAppId("storefront");

        // Assert
        id.ShouldBe(web.Id);
        id.Name.ShouldBe(new ResourceName("storefront"));
        id.Category.ShouldBe(ResourceCategory.WebApp);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - AddProject: Should declare a Web resource that runs the project when the model is built")]
    public void AddProject_WithProject_ShouldDeclareAWebResourceThatRunsTheProject()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_application);

        ProgramInfo? seen = null;
        builder.Web.AddProject<TestProjects.Storefront>("storefront", (_, web) =>
        {
            seen = web.Properties.Program;
            web.Properties.Cors.AllowedOrigins.Add("https://www.contoso.com");
        });

        // Act
        seen.ShouldBeNull();
        var model = builder.Build();

        // Assert
        var web = model.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<WebResource>();
        web.Id.ShouldBe(ResourceId.GetWebAppId("storefront"));
        web.Properties.Program.ProjectPath.ShouldBe(TestProjects.Storefront.Path);
        web.Properties.Program.AssemblyName.ShouldBe(TestProjects.Storefront.AssemblyName);
        web.Properties.Cors.AllowedOrigins.ShouldBe(["https://www.contoso.com"]);
        seen.ShouldBeSameAs(web.Properties.Program);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - AddProject: Should reject an empty resource name")]
    public void AddProject_WithEmptyName_ShouldThrow()
    {
        var builder = new ResourceModelBuilder(_application);
        Should.Throw<ArgumentException>(() => builder.Web.AddProject<TestProjects.Orders>("", (_, _) => { }));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - AddProject: Should leave the assembly name unset for a project that names none")]
    public void AddProject_WithProjectWithoutAssemblyName_ShouldLeaveTheAssemblyNameUnset()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_application);
        builder.Web.AddProject<TestProjects.Orders>("orders", (_, _) => { });

        // Act
        var model = builder.Build();

        // Assert
        var web = model.Definitions.ShouldHaveSingleItem().Resource.ShouldBeOfType<WebResource>();
        web.Properties.Program.ProjectPath.ShouldBe(TestProjects.Orders.Path);
        web.Properties.Program.AssemblyName.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - AddProject: Should refuse a null configuration")]
    public void AddProject_WithNullConfiguration_ShouldThrow()
    {
        // Arrange
        var builder = new ResourceModelBuilder(_application);

        // Act
        var exception = Should.Throw<ArgumentNullException>(() => builder.Web.AddProject<TestProjects.Orders>("orders", null!));

        // Assert
        exception.ParamName.ShouldBe("configure");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Web] - ReferenceUrl: Should point at the url output of the Web resource")]
    [InlineData(false)]
    [InlineData(true)]
    public void ReferenceUrl_OfAWebResource_ShouldPointAtItsUrlOutput(bool applicationScoped)
    {
        // Arrange
        var web = new WebResource("catalog-api");

        var tenant = new TenantId("contoso");
        ResourceScope scope = applicationScoped ? new ApplicationId(tenant, "catalog") : tenant;

        // Act
        var reference = web.ReferenceUrl(scope);
        var byName = WebResource.ReferenceUrl(scope, "catalog-api");

        // Assert
        var output = reference.ShouldBeOfType<ResourceValue<Uri>.Output>();
        output.Reference.ShouldBe(new ResourceOutputReference(new ResourceAddress(scope, web.Id), "url"));
        byName.ShouldBe(reference);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Web] - ReferenceUrl: Should refuse an empty scope or resource name")]
    public void ReferenceUrl_WithEmptyScopeOrName_ShouldThrow()
    {
        // Arrange
        var web = new WebResource("catalog-api");

        // Act
        var withoutScope = Should.Throw<ArgumentException>(() => web.ReferenceUrl(default));
        var withoutName = Should.Throw<ArgumentException>(() => WebResource.ReferenceUrl(new TenantId("contoso"), default));

        // Assert
        withoutScope.ParamName.ShouldBe("scope");
        withoutName.ParamName.ShouldBe("name");
    }
}
