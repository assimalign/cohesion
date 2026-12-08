using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceIdTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceId: Should print category and name")]
    public void Constructor_WithNameAndCategory_ShouldPrintThreeParts()
    {
        // Act
        var id = new ResourceId("storefront", new ResourceCategory("cohesion.web", "app"));

        // Assert
        id.Value.ShouldBe("cohesion.web/app/storefront");
        id.Category.ShouldBe(new ResourceCategory("cohesion.web", "app"));
        id.Name.ShouldBe(new ResourceName("storefront"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceId: Should read the three-part form")]
    public void Conversion_WithThreeParts_ShouldReadCategoryAndName()
    {
        // Act
        ResourceId id = "cohesion.web/app/storefront";

        // Assert
        id.Category.Namespace.ShouldBe("cohesion.web");
        id.Category.Type.ShouldBe("app");
        id.Name.Value.ShouldBe("storefront");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - ResourceId: Should refuse a form other than namespace/type/name")]
    [InlineData("cohesion.web/storefront")]
    [InlineData("cohesion.web/app/storefront/extra")]
    [InlineData("cohesion.web//storefront")]
    [InlineData("tenants/playground/applications/storefront")]
    [InlineData("cohesion.web/app/Storefront")]
    public void Conversion_WithInvalidForm_ShouldThrowFormatException(string value)
    {
        // Act & Assert
        Should.Throw<FormatException>(() => { ResourceId id = value; });
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceId: Should refuse the tenants namespace")]
    public void Constructor_WithTenantsNamespace_ShouldThrowFormatException()
    {
        // Act & Assert
        Should.Throw<FormatException>(() => new ResourceId("storefront", new ResourceCategory("tenants", "applications")));
        Should.Throw<FormatException>(() => { ResourceId id = "tenants/applications/storefront"; });
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceId: Should keep a default ID harmless")]
    public void Default_WhenRead_ShouldHaveNoValue()
    {
        // Arrange
        var id = default(ResourceId);

        // Assert
        id.Value.ShouldBeNull();
        id.Name.ShouldBe(default);
        id.Category.ShouldBeNull();
        id.ToString().ShouldBe(string.Empty);
    }
}
