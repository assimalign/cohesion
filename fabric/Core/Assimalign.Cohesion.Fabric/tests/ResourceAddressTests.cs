using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceAddressTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceAddress: Should print the full resource path")]
    public void Value_WithApplicationAndResource_ShouldPrintFullPath()
    {
        // Arrange
        var application = new ApplicationId(new TenantId("playground"), "storefront");
        var resource = new ResourceId("storefront", new ResourceCategory("cohesion.web", "app"));

        // Act
        var address = new ResourceAddress(application, resource);

        // Assert
        address.Value.ShouldBe("tenants/playground/applications/storefront/providers/cohesion.web/app/resources/storefront");
        address.ToString().ShouldBe(address.Value);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceAddress: Should equal an address with the same parts")]
    public void Equals_WithSameParts_ShouldBeEqual()
    {
        // Arrange
        var application = new ApplicationId(new TenantId("playground"), "storefront");
        var resource = new ResourceId("storefront", new ResourceCategory("cohesion.web", "app"));

        // Assert
        new ResourceAddress(application, resource).ShouldBe(new ResourceAddress(application, resource));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceAddress: Should print nothing for a default address")]
    public void Value_WhenDefault_ShouldBeEmpty()
    {
        // Assert
        default(ResourceAddress).Value.ShouldBe(string.Empty);
    }
}
