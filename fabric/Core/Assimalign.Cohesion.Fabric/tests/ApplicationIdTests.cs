using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ApplicationIdTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - TenantId: Should print the tenant path")]
    public void TenantId_WithName_ShouldPrintTenantPath()
    {
        // Act
        var tenant = new TenantId("playground");

        // Assert
        tenant.Value.ShouldBe("tenants/playground");
        tenant.Name.ShouldBe(new TenantName("playground"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplicationId: Should print the application path")]
    public void Constructor_WithTenantAndName_ShouldPrintApplicationPath()
    {
        // Act
        var application = new ApplicationId(new TenantId("playground"), "storefront");

        // Assert
        application.Value.ShouldBe("tenants/playground/applications/storefront");
        application.Tenant.ShouldBe(new TenantId("playground"));
        application.Name.ShouldBe(new ApplicationName("storefront"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplicationId: Should equal an ID with the same names")]
    public void Equals_WithSameNames_ShouldBeEqual()
    {
        // Arrange
        var first = new ApplicationId(new TenantId("playground"), "storefront");
        var second = new ApplicationId(new TenantId("playground"), "storefront");

        // Assert
        first.ShouldBe(second);
        (first == second).ShouldBeTrue();
        first.GetHashCode().ShouldBe(second.GetHashCode());
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplicationId: Should differ by tenant or name")]
    public void Equals_WithOtherTenantOrName_ShouldNotBeEqual()
    {
        // Arrange
        var application = new ApplicationId(new TenantId("playground"), "storefront");

        // Assert
        application.ShouldNotBe(new ApplicationId(new TenantId("other"), "storefront"));
        application.ShouldNotBe(new ApplicationId(new TenantId("playground"), "catalog"));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - ApplicationId: Should refuse a default tenant")]
    public void Constructor_WithDefaultTenant_ShouldThrowArgumentException()
    {
        // Act & Assert
        Should.Throw<ArgumentException>(() => new ApplicationId(default, "storefront"));
    }
}
