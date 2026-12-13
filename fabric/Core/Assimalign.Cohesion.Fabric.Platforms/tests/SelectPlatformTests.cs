using System;
using System.Linq;

using Assimalign.Cohesion.Fabric.Platforms.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Platforms.Tests;

/// <summary>
/// Verifies which resources <c>SelectPlatform</c> keeps and which models it refuses.
/// </summary>
public sealed class SelectPlatformTests
{
    private static readonly ApplicationId _application = new(new TenantId("contoso"), "storefront");

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should keep portable resources and the platform's resources in declaration order")]
    public void SelectPlatform_WithPlatform_ShouldKeepPortableAndMatchingResourcesInOrder()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestResource("api"))
            .AddResource(new TestPlatformResource("ingress", "kubernetes"))
            .AddResource(new TestPlatformResource("network", "docker"))
            .AddResource(new TestResource("worker"))
            .AddResource(new TestPlatformResource("policy", "kubernetes"))
            .Build();

        // Act
        var selected = model.SelectPlatform("kubernetes");

        // Assert
        selected.Scope.GetPath().ShouldBe(_application.Value);
        selected.Definitions.Select(definition => definition.Resource.Name.Value).ShouldBe(["api", "ingress", "worker", "policy"]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should match a platform name that differs only by case")]
    public void SelectPlatform_WithNameThatDiffersByCase_ShouldKeepThePlatformsResources()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestPlatformResource("ingress", "kubernetes"))
            .Build();

        // Act
        var selected = model.SelectPlatform("Kubernetes");

        // Assert
        selected.Definitions.ShouldHaveSingleItem().Resource.Name.Value.ShouldBe("ingress");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should keep only portable resources when no platform is named")]
    public void SelectPlatform_WithoutPlatform_ShouldKeepPortableResourcesOnly()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestPlatformResource("ingress", "kubernetes"))
            .AddResource(new TestResource("api"))
            .AddResource(new TestPlatformResource("network", "docker"))
            .Build();

        // Act
        var selected = model.SelectPlatform();

        // Assert
        selected.Definitions.ShouldHaveSingleItem().Resource.Name.Value.ShouldBe("api");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should keep only portable resources for a platform no resource names")]
    public void SelectPlatform_WithPlatformNoResourceNames_ShouldKeepPortableResourcesOnly()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestResource("api"))
            .AddResource(new TestPlatformResource("ingress", "kubernetes"))
            .Build();

        // Act
        var selected = model.SelectPlatform("docker");

        // Assert
        selected.Definitions.ShouldHaveSingleItem().Resource.Name.Value.ShouldBe("api");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should return an empty model when it keeps no resource")]
    public void SelectPlatform_WithNothingToKeep_ShouldReturnEmptyModel()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestPlatformResource("ingress", "kubernetes"))
            .Build();

        // Act
        var selected = model.SelectPlatform("docker");

        // Assert
        selected.Scope.GetPath().ShouldBe(_application.Value);
        selected.Definitions.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should return a new model and leave the source model unchanged")]
    public void SelectPlatform_WithPlatform_ShouldLeaveSourceModelUnchanged()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestResource("api"))
            .AddResource(new TestPlatformResource("network", "docker"))
            .Build();

        // Act
        var selected = model.SelectPlatform("kubernetes");

        // Assert
        selected.ShouldNotBeSameAs(model);
        model.Definitions.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should keep each selected definition unchanged, with a prerequisite it did not select")]
    public void SelectPlatform_WithPrerequisiteOnAnotherPlatform_ShouldKeepTheDefinitionUnchanged()
    {
        // Arrange
        var network = new TestPlatformResource("network", "docker");
        var model = new ResourceModelBuilder(_application)
            .AddResource(network)
            .AddResource(context =>
            {
                context.Require(network.Id);
                return new TestResource("api");
            })
            .Build();

        // Act
        var selected = model.SelectPlatform("kubernetes");

        // Assert
        var definition = selected.Definitions.ShouldHaveSingleItem();
        definition.ShouldBeSameAs(model.Definitions[1]);
        definition.Resource.DependsOn.ShouldBe([network.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should refuse a null model")]
    public void SelectPlatform_WithNullModel_ShouldThrow()
    {
        // Arrange
        ResourceModel model = null!;

        // Act
        var exception = Should.Throw<ArgumentNullException>(() => model.SelectPlatform("kubernetes"));

        // Assert
        exception.ParamName.ShouldBe("manifest");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should refuse a requested platform that has no value")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void SelectPlatform_WithPlatformWithoutValue_ShouldThrow(string? platform)
    {
        // Arrange
        var model = new ResourceModelBuilder(_application).AddResource(new TestResource("api")).Build();

        // Act
        var exception = Should.Throw<ArgumentException>(() => model.SelectPlatform(new PlatformName(platform!)));

        // Assert
        exception.ParamName.ShouldBe("platform");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should refuse a model with a missing definition")]
    public void SelectPlatform_WithMissingDefinition_ShouldThrow()
    {
        // Arrange
        var resource = new TestResource("api");
        var model = new ResourceModel(_application, [new ResourceDefinition(resource, resource.Id.Category), null!]);

        // Act
        var exception = Should.Throw<ArgumentException>(() => model.SelectPlatform());

        // Assert
        exception.ParamName.ShouldBe("manifest");
        exception.Message.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should refuse two definitions with one resource ID, naming the ID")]
    public void SelectPlatform_WithDuplicateResourceId_ShouldThrow()
    {
        // Arrange
        var first = new TestResource("api");
        var second = new TestResource("api");
        var model = new ResourceModel(_application, [new ResourceDefinition(first, first.Id.Category), new ResourceDefinition(second, second.Id.Category)]);

        // Act
        var exception = Should.Throw<ArgumentException>(() => model.SelectPlatform());

        // Assert
        exception.ParamName.ShouldBe("manifest");
        exception.Message.ShouldContain(first.Id.Value, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should refuse a platform resource that names no platform")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void SelectPlatform_WithPlatformResourceWithoutPlatform_ShouldThrow(string? platform)
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestPlatformResource("ingress", new PlatformName(platform!)))
            .Build();

        // Act
        var exception = Should.Throw<ArgumentException>(() => model.SelectPlatform("kubernetes"));

        // Assert
        exception.ParamName.ShouldBe("manifest");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Platforms] - SelectPlatform: Should refuse a platform resource that names no platform when it selects portable resources only")]
    public void SelectPlatform_WithoutPlatformAndPlatformResourceWithoutPlatform_ShouldThrow()
    {
        // Arrange
        var model = new ResourceModelBuilder(_application)
            .AddResource(new TestPlatformResource("ingress", default))
            .Build();

        // Act
        var exception = Should.Throw<ArgumentException>(() => model.SelectPlatform());

        // Assert
        exception.ParamName.ShouldBe("manifest");
    }
}
