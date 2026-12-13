using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceAddressTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - ResourceAddress: Should locate the same resource ID under distinct provider routes")]
    public void Value_WithDifferentScopes_ShouldLocateDistinctResources()
    {
        // Arrange
        var tenant = new TenantId("playground");
        var resource = new ResourceId("catalog", new ResourceCategory("cohesion.web", "app"));

        // Act
        var foundation = new ResourceAddress(tenant, resource);
        var storefront = new ResourceAddress(new ApplicationId(tenant, "storefront"), resource);

        // Assert
        foundation.Value.ShouldBe("tenants/playground/providers/cohesion.web/app/resources/catalog");
        storefront.Value.ShouldBe("tenants/playground/applications/storefront/providers/cohesion.web/app/resources/catalog");
        foundation.ShouldNotBe(storefront);
    }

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
