using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

public class IdentityAppDescriptorTests
{
    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should start as a registration that only exposes an API")]
    public void Constructor_ShouldStartEmptyWithTheDefaultLifetime()
    {
        // Act
        var descriptor = new IdentityAppDescriptor();

        // Assert
        descriptor.Id.ShouldBe(IdentityAppId.Empty);
        descriptor.DisplayName.ShouldBeNull();
        descriptor.Description.ShouldBeNull();
        descriptor.Grants.ShouldBe(IdentityAppGrants.None);
        descriptor.AccessTokenLifetime.ShouldBe(IdentityApp.DefaultAccessTokenLifetime);
        descriptor.Redirects.ShouldBeEmpty();
        descriptor.Credentials.ShouldBeEmpty();
        descriptor.Audiences.ShouldBeEmpty();
        descriptor.Scopes.ShouldBeEmpty();
        descriptor.Roles.ShouldBeEmpty();
        descriptor.Permissions.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - From: Should copy the contents of a registration")]
    public void From_WithARegistration_ShouldCopyItsContents()
    {
        // Arrange
        IdentityApp app = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            DisplayName = "Orders",
            Description = "Takes orders.",
            Grants = IdentityAppGrants.AuthorizationCode | IdentityAppGrants.ClientCredentials,
            AccessTokenLifetime = TimeSpan.FromMinutes(5),
            Redirects = { IdentityAppRedirect.Native("com.example.orders:/callback") },
            Credentials = { IdentityAppSecretCredential.Generate("primary", out _) },
            Audiences = { "api://orders" },
            Scopes = { IdentityAppScope.Create("orders.read") },
            Roles = { IdentityAppRole.Create("orders.process", IdentityAppRoleMembers.Applications) },
            Permissions = { IdentityAppPermission.Application(IdentityAppId.FromName("orders"), "orders.process") },
        });

        // Act
        IdentityAppDescriptor descriptor = IdentityAppDescriptor.From(app);

        // Assert
        descriptor.Id.ShouldBe(app.Id);
        descriptor.DisplayName.ShouldBe("Orders");
        descriptor.Description.ShouldBe("Takes orders.");
        descriptor.Grants.ShouldBe(app.Grants);
        descriptor.AccessTokenLifetime.ShouldBe(TimeSpan.FromMinutes(5));
        descriptor.Redirects.ShouldBe(app.Redirects);
        descriptor.Credentials.ShouldBe(app.Credentials);
        descriptor.Audiences.ShouldBe(app.Audiences);
        descriptor.Scopes.ShouldBe(app.Scopes);
        descriptor.Roles.ShouldBe(app.Roles);
        descriptor.Permissions.ShouldBe(app.Permissions);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - From: Should give a copy that changes no registration")]
    public void From_ThenEditing_ShouldLeaveTheRegistrationAsItWas()
    {
        // Arrange
        IdentityApp app = TestApps.Api();
        IdentityAppDescriptor descriptor = IdentityAppDescriptor.From(app);

        // Act
        descriptor.DisplayName = "Renamed";
        descriptor.Scopes.Add(IdentityAppScope.Create("orders.write"));
        IdentityApp replacement = IdentityApp.Create(descriptor);

        // Assert
        app.DisplayName.ShouldBe("Orders API");
        app.Scopes.Count.ShouldBe(1);
        replacement.DisplayName.ShouldBe("Renamed");
        replacement.Scopes.Select(scope => scope.Name.Value).ShouldBe(["orders.read", "orders.write"]);
        replacement.Id.ShouldBe(app.Id);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - From: Should not copy what a registry sets")]
    public void From_WithALockedOrStoredRegistration_ShouldProduceOneThatIsNeither()
    {
        // Arrange
        IdentityApp locked = TestApps.Api().AsLocked();
        IdentityApp stored = TestApps.Api().AsStored(new IdentityHubRecordVersion("5"));

        // Act
        IdentityApp fromLocked = IdentityApp.Create(IdentityAppDescriptor.From(locked));
        IdentityApp fromStored = IdentityApp.Create(IdentityAppDescriptor.From(stored));

        // Assert
        fromLocked.IsLocked.ShouldBeFalse();
        fromStored.Version.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - From: Should refuse a null registration")]
    public void From_WithANullRegistration_ShouldThrowArgumentNullException()
    {
        // Act
        ArgumentNullException exception = Should.Throw<ArgumentNullException>(() => IdentityAppDescriptor.From(null!));

        // Assert
        exception.ParamName.ShouldBe("app");
    }
}
