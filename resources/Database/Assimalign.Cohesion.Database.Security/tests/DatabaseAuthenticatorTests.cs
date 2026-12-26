using System;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// Tests for the authenticator base (#1258): what <see cref="DatabaseAuthenticator.AuthenticateAsync"/>
/// checks before and after a derived authenticator's core runs, and the built-in
/// <see cref="DatabaseAuthenticator.AllowAll"/>.
/// </summary>
public class DatabaseAuthenticatorTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Security] - Authenticator: AllowAll accepts any principal and evidence")]
    public async Task AllowAll_AnyPrincipal_ShouldAuthenticate()
    {
        // Arrange
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var caller = await DatabaseAuthenticator.AllowAll.AuthenticateAsync("appdb", "svc-user", new byte[] { 1, 2, 3 }, source.Token);

        // Assert: the claimed name is all that is known.
        var identity = caller.ShouldNotBeNull().Identity.ShouldNotBeNull();
        identity.Name.ShouldBe("svc-user");
        identity.AuthenticationType.ShouldBe("AllowAll");
        identity.IsAuthenticated.ShouldBeTrue();
        caller.Claims.ShouldHaveSingleItem().Type.ShouldBe(ClaimTypes.Name);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Authenticator: AllowAll refuses a blank principal")]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AllowAll_BlankPrincipal_ShouldRefuse(string principal)
    {
        // Act
        var caller = await DatabaseAuthenticator.AllowAll.AuthenticateAsync("appdb", principal, ReadOnlyMemory<byte>.Empty);

        // Assert
        caller.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Authenticator: a principal whose identity is not authenticated is refused")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AuthenticateAsync_IdentityNotAuthenticated_ShouldRefuse(bool deferred)
    {
        // Arrange: no identity, one without an authentication type, and one such before a proven one.
        var unproven = new ClaimsIdentity([new Claim("sub", "0b1c"), new Claim(ClaimTypes.Name, "svc-user")]);
        ClaimsPrincipal[] principals = [new(), new(unproven), new([unproven, new ClaimsIdentity("Test")])];

        foreach (var principal in principals)
        {
            DatabaseAuthenticator authenticator = deferred ? new DeferredAuthenticator(principal) : new RecordingAuthenticator(principal);

            // Act
            var caller = await authenticator.AuthenticateAsync("appdb", "svc-user", ReadOnlyMemory<byte>.Empty);

            // Assert
            caller.ShouldBeNull();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Authenticator: the core receives the caller's arguments and its result is returned")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthenticateAsync_ValidArguments_ShouldForwardToTheCore(bool accepted)
    {
        // Arrange
        var expected = accepted ? new ClaimsPrincipal(new GenericIdentity("svc-user")) : null;
        var authenticator = new RecordingAuthenticator(expected);
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var caller = await authenticator.AuthenticateAsync("appdb", "svc-user", new byte[] { 7, 8 }, source.Token);

        // Assert
        caller.ShouldBeSameAs(expected);
        authenticator.Calls.ShouldBe(1);
        authenticator.Database.ShouldBe("appdb");
        authenticator.Principal.ShouldBe("svc-user");
        authenticator.Evidence.ShouldBe(new byte[] { 7, 8 });
        authenticator.Token.ShouldBe(source.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - Authenticator: a canceled token throws before the core runs")]
    public async Task AuthenticateAsync_CanceledToken_ShouldThrowWithoutCallingTheCore()
    {
        // Arrange
        var authenticator = new RecordingAuthenticator(new ClaimsPrincipal(new GenericIdentity("svc-user")));
        using var source = new CancellationTokenSource();
        source.Cancel();

        // Act / Assert
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await authenticator.AuthenticateAsync("appdb", "svc-user", ReadOnlyMemory<byte>.Empty, source.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await DatabaseAuthenticator.AllowAll.AuthenticateAsync("appdb", "svc-user", ReadOnlyMemory<byte>.Empty, source.Token));
        authenticator.Calls.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Authenticator: a null database or principal is rejected before the core runs")]
    [InlineData(null, "svc-user", "database")]
    [InlineData("appdb", null, "principal")]
    public async Task AuthenticateAsync_NullDatabaseOrPrincipal_ShouldThrowWithoutCallingTheCore(string? database, string? principal, string parameter)
    {
        // Arrange
        var authenticator = new RecordingAuthenticator(new ClaimsPrincipal(new GenericIdentity("svc-user")));

        // Act
        var exception = await Should.ThrowAsync<ArgumentNullException>(async () =>
            await authenticator.AuthenticateAsync(database!, principal!, ReadOnlyMemory<byte>.Empty, CancellationToken.None));

        // Assert
        exception.ParamName.ShouldBe(parameter);
        authenticator.Calls.ShouldBe(0);
    }
}
