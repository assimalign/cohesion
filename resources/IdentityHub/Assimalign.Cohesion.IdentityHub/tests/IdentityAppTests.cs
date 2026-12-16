using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

/// <summary>
/// An app registration is checked as a whole when it is created, so one that exists is consistent.
/// </summary>
public class IdentityAppTests
{
    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should snapshot every part of a descriptor")]
    public void Create_WithACompleteDescriptor_ShouldSnapshotEveryPart()
    {
        // Arrange
        IdentityAppSecretCredential secret = IdentityAppSecretCredential.Generate("primary", out _);
        var descriptor = new IdentityAppDescriptor
        {
            Id = IdentityAppId.FromName("orders"),
            DisplayName = "Orders",
            Description = "Takes orders.\nShips them.",
            Grants = IdentityAppGrants.AuthorizationCode | IdentityAppGrants.ClientCredentials | IdentityAppGrants.RefreshToken,
            AccessTokenLifetime = TimeSpan.FromMinutes(20),
            Redirects = { IdentityAppRedirect.Web("https://orders.example/signin") },
            Credentials = { secret },
            Audiences = { "api://orders" },
            Scopes = { IdentityAppScope.Create("orders.read") },
            Roles = { IdentityAppRole.Create("orders.process", IdentityAppRoleMembers.Applications) },
            Permissions = { IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), "invoices.read") },
        };

        // Act
        IdentityApp app = IdentityApp.Create(descriptor);

        // Assert
        app.Id.ShouldBe(IdentityAppId.FromName("orders"));
        app.DisplayName.ShouldBe("Orders");
        app.Description.ShouldBe("Takes orders.\nShips them.");
        app.Grants.ShouldBe(descriptor.Grants);
        app.AccessTokenLifetime.ShouldBe(TimeSpan.FromMinutes(20));
        app.Redirects.Single().Uri.ShouldBe("https://orders.example/signin");
        app.Credentials.Single().ShouldBeSameAs(secret);
        app.Audiences.Single().Value.ShouldBe("api://orders");
        app.Scopes.Single().Name.Value.ShouldBe("orders.read");
        app.Roles.Single().Name.Value.ShouldBe("orders.process");
        app.Permissions.Single().ShouldBe(IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), "invoices.read"));
        app.IsConfidential.ShouldBeTrue();
        app.IsLocked.ShouldBeFalse();
        app.Version.ShouldBeNull();
        app.ToString().ShouldBe("e2b89555-2aff-5db0-afe6-8c8b4e065cdf");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should apply the defaults of a registration that only names itself")]
    public void Create_WithOnlyAnIdentifier_ShouldApplyTheDefaults()
    {
        // Act
        IdentityApp app = IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Description = string.Empty });

        // Assert
        app.DisplayName.ShouldBe("e2b89555-2aff-5db0-afe6-8c8b4e065cdf");
        app.Description.ShouldBeNull();
        app.Grants.ShouldBe(IdentityAppGrants.None);
        app.AccessTokenLifetime.ShouldBe(TimeSpan.FromHours(1));
        app.IsConfidential.ShouldBeFalse();
        app.Redirects.ShouldBeEmpty();
        app.Credentials.ShouldBeEmpty();
        app.Audiences.ShouldBeEmpty();
        app.Scopes.ShouldBeEmpty();
        app.Roles.ShouldBeEmpty();
        app.Permissions.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should not change when the descriptor changes afterwards")]
    public void Create_ThenChangingTheDescriptor_ShouldNotChangeTheRegistration()
    {
        // Arrange
        var descriptor = new IdentityAppDescriptor { Id = IdentityAppId.FromName("orders-api"), Audiences = { "api://orders" } };
        IdentityApp app = IdentityApp.Create(descriptor);

        // Act
        descriptor.DisplayName = "Changed";
        descriptor.Audiences.Add("api://changed");

        // Assert
        app.DisplayName.ShouldBe("bec0a3ee-3f3c-599e-bd0b-3b7194e035ba");
        app.Audiences.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a null descriptor and a missing identifier")]
    public void Create_WithNoDescriptorOrIdentifier_ShouldThrow()
    {
        // Act
        ArgumentNullException nullDescriptor = Should.Throw<ArgumentNullException>(() => IdentityApp.Create(null!));
        ArgumentException noId = Should.Throw<ArgumentException>(() => IdentityApp.Create(new IdentityAppDescriptor()));

        // Assert
        nullDescriptor.ParamName.ShouldBe("descriptor");
        noId.ParamName.ShouldBe("descriptor");
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a display name outside its rule and name the registration")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Orders\nAPI")]
    public void Create_WithADisplayNameOutsideItsRule_ShouldThrowArgumentException(string displayName)
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), DisplayName = displayName }));

        // Assert
        exception.ParamName.ShouldBe("descriptor");
        exception.Message.ShouldContain($"'{IdentityAppId.FromName("orders")}'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should accept text at its limit and refuse it beyond")]
    public void Create_WithTextAtAndBeyondItsLimit_ShouldAcceptTheLimitOnly()
    {
        // Arrange
        string longestName = new('n', IdentityApp.MaxDisplayNameLength);
        string longestDescription = new('d', IdentityApp.MaxDescriptionLength);

        // Act
        IdentityApp atLimit = IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), DisplayName = longestName, Description = longestDescription });
        ArgumentException longName = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), DisplayName = longestName + "n" }));
        ArgumentException longDescription = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Description = longestDescription + "d" }));
        ArgumentException controlDescription = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Description = "bell\u0007" }));

        // Assert
        atLimit.DisplayName.ShouldBe(longestName);
        atLimit.Description.ShouldBe(longestDescription);
        longName.Message.ShouldContain("display name");
        longDescription.Message.ShouldContain("description");
        controlDescription.Message.ShouldContain("description");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a grant the hub does not define")]
    public void Create_WithAnUndefinedGrant_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Grants = (IdentityAppGrants)16 }));

        // Assert
        exception.Message.ShouldContain($"'{IdentityAppId.FromName("orders")}'", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse an access token lifetime that is not positive or is longer than a day")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData((24 * 60 * 60) + 1)]
    public void Create_WithALifetimeOutOfRange_ShouldThrowArgumentOutOfRangeException(int seconds)
    {
        // Act
        ArgumentOutOfRangeException exception = Should.Throw<ArgumentOutOfRangeException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), AccessTokenLifetime = TimeSpan.FromSeconds(seconds) }));

        // Assert
        exception.ParamName.ShouldBe("descriptor");
        exception.ActualValue.ShouldBe(TimeSpan.FromSeconds(seconds));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should accept the longest access token lifetime")]
    public void Create_WithTheLongestLifetime_ShouldKeepIt()
    {
        // Act
        IdentityApp app = IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), AccessTokenLifetime = IdentityApp.MaxAccessTokenLifetime });

        // Assert
        IdentityApp.MaxAccessTokenLifetime.ShouldBe(TimeSpan.FromHours(24));
        IdentityApp.DefaultAccessTokenLifetime.ShouldBe(TimeSpan.FromHours(1));
        app.AccessTokenLifetime.ShouldBe(TimeSpan.FromHours(24));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse the authorization code grant without a redirect")]
    public void Create_WithAuthorizationCodeAndNoRedirect_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders-web"), Grants = IdentityAppGrants.AuthorizationCode }));

        // Assert
        exception.Message.ShouldContain("redirect");
        exception.Message.ShouldContain($"'{IdentityAppId.FromName("orders-web")}'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a redirect on a registration that does not use the authorization code grant")]
    public void Create_WithARedirectAndNoAuthorizationCode_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-device"),
            Grants = IdentityAppGrants.DeviceCode,
            Redirects = { IdentityAppRedirect.Web("https://orders.example/signin") },
        }));

        // Assert
        exception.Message.ShouldContain("redirect");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse the client credentials grant without a credential")]
    public void Create_WithClientCredentialsAndNoCredential_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders-daemon"), Grants = IdentityAppGrants.ClientCredentials }));

        // Assert
        exception.Message.ShouldContain("credential");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse refresh tokens without a grant that issues them")]
    public void Create_WithRefreshTokenAlone_ShouldThrowArgumentException()
    {
        // Arrange
        IdentityAppSecretCredential secret = IdentityAppSecretCredential.Generate("primary", out _);

        // Act
        ArgumentException alone = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Grants = IdentityAppGrants.RefreshToken }));
        ArgumentException withClientCredentials = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Grants = IdentityAppGrants.RefreshToken | IdentityAppGrants.ClientCredentials,
            Credentials = { secret },
        }));
        IdentityApp withDeviceCode = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Grants = IdentityAppGrants.RefreshToken | IdentityAppGrants.DeviceCode,
        });

        // Assert
        alone.Message.ShouldContain("refresh");
        withClientCredentials.Message.ShouldContain("refresh");
        withDeviceCode.Grants.HasFlag(IdentityAppGrants.RefreshToken).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a scope or a role on a registration that exposes no audience")]
    public void Create_WithAScopeOrRoleAndNoAudience_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException scope = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders-api"), Scopes = { IdentityAppScope.Create("orders.read") } }));
        ArgumentException role = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-api"),
            Roles = { IdentityAppRole.Create("orders.process", IdentityAppRoleMembers.Users) },
        }));

        // Assert
        scope.Message.ShouldContain("audience");
        role.Message.ShouldContain("audience");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse the same redirect, credential, audience, scope, role, or permission twice")]
    public void Create_WithARepeatedEntry_ShouldThrowArgumentExceptionNamingIt()
    {
        // Arrange
        IdentityAppSecretCredential first = IdentityAppSecretCredential.Generate("primary", out _);
        IdentityAppSecretCredential second = IdentityAppSecretCredential.Generate("primary", out _);

        // Act
        ArgumentException redirect = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Grants = IdentityAppGrants.AuthorizationCode,
            Redirects =
            {
                IdentityAppRedirect.Web("https://orders.example/signin"),
                IdentityAppRedirect.SinglePage("https://orders.example/signin"),
            },
        }));
        ArgumentException credential = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Credentials = { first, second } }));
        ArgumentException audience = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Audiences = { "api://orders", "api://orders" } }));
        ArgumentException scope = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Audiences = { "api://orders" },
            Scopes = { IdentityAppScope.Create("orders.read"), IdentityAppScope.Create("orders.read", "Again") },
        }));
        ArgumentException role = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Audiences = { "api://orders" },
            Roles =
            {
                IdentityAppRole.Create("orders.process", IdentityAppRoleMembers.Users),
                IdentityAppRole.Create("orders.process", IdentityAppRoleMembers.Applications),
            },
        }));
        ArgumentException permission = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Permissions =
            {
                IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), "invoices.read"),
                IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), "invoices.read"),
            },
        }));

        // Assert
        redirect.Message.ShouldContain("https://orders.example/signin", Case.Sensitive);
        credential.Message.ShouldContain("'primary'", Case.Sensitive);
        audience.Message.ShouldContain("'api://orders'", Case.Sensitive);
        scope.Message.ShouldContain("'orders.read'", Case.Sensitive);
        role.Message.ShouldContain("'orders.process'", Case.Sensitive);
        permission.Message.ShouldContain($"{IdentityAppId.FromName("billing-api")}/invoices.read", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should allow a scope and a role of one name, and one name under both permission kinds")]
    public void Create_WithOneNameAsScopeAndRole_ShouldCreate()
    {
        // Act
        IdentityApp app = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-api"),
            Audiences = { "api://orders" },
            Scopes = { IdentityAppScope.Create("orders.read") },
            Roles = { IdentityAppRole.Create("orders.read", IdentityAppRoleMembers.Applications) },
            Permissions =
            {
                IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read"),
                IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.read"),
            },
        });

        // Assert
        app.Scopes.Count.ShouldBe(1);
        app.Roles.Count.ShouldBe(1);
        app.Permissions.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse an empty entry in a list")]
    public void Create_WithAnEmptyEntry_ShouldThrowArgumentExceptionNamingTheList()
    {
        // Act
        ArgumentException redirect = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders"),
            Grants = IdentityAppGrants.AuthorizationCode,
            Redirects = { default },
        }));
        ArgumentException credential = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Credentials = { null! } }));
        ArgumentException audience = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Audiences = { default } }));
        ArgumentException scope = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Audiences = { "api://orders" }, Scopes = { null! } }));
        ArgumentException role = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Audiences = { "api://orders" }, Roles = { null! } }));
        ArgumentException permission = Should.Throw<ArgumentException>(
            () => IdentityApp.Create(new() { Id = IdentityAppId.FromName("orders"), Permissions = { default } }));

        // Assert
        redirect.Message.ShouldContain("'Redirects'", Case.Sensitive);
        credential.Message.ShouldContain("'Credentials'", Case.Sensitive);
        audience.Message.ShouldContain("'Audiences'", Case.Sensitive);
        scope.Message.ShouldContain("'Scopes'", Case.Sensitive);
        role.Message.ShouldContain("'Roles'", Case.Sensitive);
        permission.Message.ShouldContain("'Permissions'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should accept every list at its limit and refuse one entry more")]
    public void Create_WithListsAtAndBeyondTheirLimits_ShouldAcceptTheLimitsOnly()
    {
        // Act
        IdentityApp atLimit = IdentityApp.Create(Maximal());
        ArgumentException redirects = Should.Throw<ArgumentException>(() =>
        {
            IdentityAppDescriptor descriptor = Maximal();
            descriptor.Redirects.Add(IdentityAppRedirect.Web("https://orders.example/one-more"));
            IdentityApp.Create(descriptor);
        });
        ArgumentException credentials = Should.Throw<ArgumentException>(() =>
        {
            IdentityAppDescriptor descriptor = Maximal();
            descriptor.Credentials.Add(IdentityAppSecretCredential.Generate("one-more", out _));
            IdentityApp.Create(descriptor);
        });
        ArgumentException audiences = Should.Throw<ArgumentException>(() =>
        {
            IdentityAppDescriptor descriptor = Maximal();
            descriptor.Audiences.Add("api://one-more");
            IdentityApp.Create(descriptor);
        });
        ArgumentException scopes = Should.Throw<ArgumentException>(() =>
        {
            IdentityAppDescriptor descriptor = Maximal();
            descriptor.Scopes.Add(IdentityAppScope.Create("one.more"));
            IdentityApp.Create(descriptor);
        });
        ArgumentException roles = Should.Throw<ArgumentException>(() =>
        {
            IdentityAppDescriptor descriptor = Maximal();
            descriptor.Roles.Add(IdentityAppRole.Create("one.more", IdentityAppRoleMembers.Users));
            IdentityApp.Create(descriptor);
        });
        ArgumentException permissions = Should.Throw<ArgumentException>(() =>
        {
            IdentityAppDescriptor descriptor = Maximal();
            descriptor.Permissions.Add(IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), "one.more"));
            IdentityApp.Create(descriptor);
        });

        // Assert
        atLimit.Redirects.Count.ShouldBe(64);
        atLimit.Credentials.Count.ShouldBe(16);
        atLimit.Audiences.Count.ShouldBe(8);
        atLimit.Scopes.Count.ShouldBe(64);
        atLimit.Roles.Count.ShouldBe(64);
        atLimit.Permissions.Count.ShouldBe(128);
        redirects.Message.ShouldContain("'Redirects' holds at most 64", Case.Sensitive);
        credentials.Message.ShouldContain("'Credentials' holds at most 16", Case.Sensitive);
        audiences.Message.ShouldContain("'Audiences' holds at most 8", Case.Sensitive);
        scopes.Message.ShouldContain("'Scopes' holds at most 64", Case.Sensitive);
        roles.Message.ShouldContain("'Roles' holds at most 64", Case.Sensitive);
        permissions.Message.ShouldContain("'Permissions' holds at most 128", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse a permission on itself that names no scope it exposes")]
    public void Create_WithADelegatedPermissionOnItselfThatNamesNoScope_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-api"),
            Audiences = { "api://orders" },
            Scopes = { IdentityAppScope.Create("orders.read") },
            Permissions = { IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.write") },
        }));

        // Assert
        exception.Message.ShouldContain("'orders.write'", Case.Sensitive);
        exception.Message.ShouldContain("scope");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should refuse an application permission on itself for a role open to users only")]
    public void Create_WithAnApplicationPermissionOnItselfForAUserRole_ShouldThrowArgumentException()
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-api"),
            Audiences = { "api://orders" },
            Roles = { IdentityAppRole.Create("orders.approve", IdentityAppRoleMembers.Users) },
            Permissions = { IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.approve") },
        }));

        // Assert
        exception.Message.ShouldContain("'orders.approve'", Case.Sensitive);
        exception.Message.ShouldContain("role");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Create: Should leave a permission on another registration unresolved")]
    public void Create_WithAPermissionOnAnotherRegistration_ShouldNotResolveIt()
    {
        // Act
        IdentityApp app = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-web"),
            Permissions = { IdentityAppPermission.Delegated(IdentityAppId.FromName("no-such-api"), "no.such.scope") },
        });

        // Assert
        app.Permissions.Single().Resource.ShouldBe(IdentityAppId.FromName("no-such-api"));
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Exposes: Should match a scope for a delegated permission and an application role for an application one")]
    public void Exposes_WithEachPermissionKind_ShouldMatchWhatTheRegistrationExposes()
    {
        // Arrange
        IdentityApp api = IdentityApp.Create(new()
        {
            Id = IdentityAppId.FromName("orders-api"),
            Audiences = { "api://orders" },
            Scopes = { IdentityAppScope.Create("orders.read") },
            Roles =
            {
                IdentityAppRole.Create("orders.process", IdentityAppRoleMembers.Applications),
                IdentityAppRole.Create("orders.approve", IdentityAppRoleMembers.Users),
            },
        });

        // Act + Assert
        api.Exposes(IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.read")).ShouldBeTrue();
        api.Exposes(IdentityAppPermission.Delegated(IdentityAppId.FromName("orders-api"), "orders.process")).ShouldBeFalse();
        api.Exposes(IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.process")).ShouldBeTrue();
        api.Exposes(IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.approve")).ShouldBeFalse();
        api.Exposes(IdentityAppPermission.Application(IdentityAppId.FromName("orders-api"), "orders.read")).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - AsLocked, AsStored: Should set what a registry says about a registration and nothing else")]
    public void AsLockedAndAsStored_ShouldSetOnlyTheRegistryState()
    {
        // Arrange
        IdentityApp app = TestApps.Api();

        // Act
        IdentityApp locked = app.AsStored(new IdentityHubRecordVersion("3")).AsLocked();
        IdentityApp stored = locked.AsStored(new IdentityHubRecordVersion("4"));

        // Assert
        locked.IsLocked.ShouldBeTrue();
        locked.Version.ShouldBeNull();
        stored.IsLocked.ShouldBeFalse();
        stored.Version!.Value.Value.ShouldBe("4");
        stored.Audiences.ShouldBeSameAs(app.Audiences);
        app.IsLocked.ShouldBeFalse();
        app.Version.ShouldBeNull();
    }

    /// <summary>
    /// A descriptor with every list at its limit.
    /// </summary>
    internal static IdentityAppDescriptor Maximal()
    {
        var descriptor = new IdentityAppDescriptor
        {
            Id = IdentityAppId.FromName("orders"),
            Grants = IdentityAppGrants.AuthorizationCode | IdentityAppGrants.ClientCredentials,
        };

        for (int index = 0; index < IdentityApp.MaxRedirectCount; index++)
        {
            descriptor.Redirects.Add(IdentityAppRedirect.Web($"https://orders.example/signin/{index}"));
        }

        for (int index = 0; index < IdentityApp.MaxCredentialCount; index++)
        {
            descriptor.Credentials.Add(IdentityAppSecretCredential.Generate($"secret-{index}", out _));
        }

        for (int index = 0; index < IdentityApp.MaxAudienceCount; index++)
        {
            descriptor.Audiences.Add($"api://orders/{index}");
        }

        for (int index = 0; index < IdentityApp.MaxScopeCount; index++)
        {
            descriptor.Scopes.Add(IdentityAppScope.Create($"orders.scope.{index}"));
        }

        for (int index = 0; index < IdentityApp.MaxRoleCount; index++)
        {
            descriptor.Roles.Add(IdentityAppRole.Create($"orders.role.{index}", IdentityAppRoleMembers.Applications));
        }

        for (int index = 0; index < IdentityApp.MaxPermissionCount; index++)
        {
            descriptor.Permissions.Add(IdentityAppPermission.Delegated(IdentityAppId.FromName("billing-api"), $"invoices.scope.{index}"));
        }

        return descriptor;
    }
}
