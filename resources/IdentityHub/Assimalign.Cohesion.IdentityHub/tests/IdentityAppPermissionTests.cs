using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

public class IdentityAppPermissionTests
{
    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Delegated: Should name a scope of an API")]
    public void Delegated_WithAResourceAndAScope_ShouldCreateADelegatedPermission()
    {
        // Act
        IdentityAppPermission permission = IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read");

        // Assert
        permission.Resource.ShouldBe(IdentityAppId.FromName("orders-api"));
        permission.Name.Value.ShouldBe("orders.read");
        permission.Kind.ShouldBe(IdentityAppPermissionKind.Delegated);
        permission.ToString().ShouldBe("bec0a3ee-3f3c-599e-bd0b-3b7194e035ba/orders.read (Delegated)");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Application: Should name a role of an API")]
    public void Application_WithAResourceAndARole_ShouldCreateAnApplicationPermission()
    {
        // Act
        IdentityAppPermission permission = IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.process");

        // Assert
        permission.Kind.ShouldBe(IdentityAppPermissionKind.Application);
        permission.ToString().ShouldBe("bec0a3ee-3f3c-599e-bd0b-3b7194e035ba/orders.process (Application)");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should refuse a default resource, a default name, and an undefined kind")]
    public void Constructor_WithAMissingPart_ShouldThrow()
    {
        // Act
        ArgumentException noResource = Should.Throw<ArgumentException>(
            () => IdentityAppPermission.Delegated(default, "orders.read"));
        ArgumentException noName = Should.Throw<ArgumentException>(
            () => IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), default));
        ArgumentOutOfRangeException noKind = Should.Throw<ArgumentOutOfRangeException>(
            () => new IdentityAppPermission(IdentityAppId.FromName("orders-api"), "orders.read", IdentityAppPermissionKind.None));
        ArgumentOutOfRangeException undefinedKind = Should.Throw<ArgumentOutOfRangeException>(
            () => new IdentityAppPermission(IdentityAppId.FromName("orders-api"), "orders.read", (IdentityAppPermissionKind)9));

        // Assert
        noResource.ParamName.ShouldBe("resource");
        noName.ParamName.ShouldBe("name");
        noKind.ParamName.ShouldBe("kind");
        undefinedKind.ParamName.ShouldBe("kind");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Equals: Should tell a delegated permission from an application one of the same name")]
    public void Equals_WithTheSameNameAndAnotherKind_ShouldNotBeEqual()
    {
        // Arrange
        IdentityAppPermission delegated = IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read");

        // Act
        bool same = delegated == IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read");
        bool otherKind = delegated == IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.read");
        bool otherResource = delegated == IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), "orders.read");

        // Assert
        same.ShouldBeTrue();
        otherKind.ShouldBeFalse();
        otherResource.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Default: Should hold nothing and print as empty")]
    public void Default_ShouldHoldNothing()
    {
        // Act
        IdentityAppPermission permission = default;

        // Assert
        permission.Resource.ShouldBe(IdentityAppId.Empty);
        permission.Kind.ShouldBe(IdentityAppPermissionKind.None);
        permission.ToString().ShouldBeEmpty();
    }
}
