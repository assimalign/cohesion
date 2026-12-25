using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// Tests for the authenticator base (#1258): what <see cref="DatabaseAuthenticator.AuthenticateAsync"/>
/// checks before a derived authenticator's core runs, and the built-in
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
        var identity = await DatabaseAuthenticator.AllowAll.AuthenticateAsync("appdb", "svc-user", new byte[] { 1, 2, 3 }, source.Token);

        // Assert
        identity.ShouldNotBeNull();
        identity.Subject.ShouldBe("svc-user");
        identity.Name.ShouldBe("svc-user");
        identity.Issuer.ShouldBeNull();
        identity.Groups.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Authenticator: AllowAll refuses a blank principal")]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AllowAll_BlankPrincipal_ShouldRefuse(string principal)
    {
        // Act
        var identity = await DatabaseAuthenticator.AllowAll.AuthenticateAsync("appdb", principal, ReadOnlyMemory<byte>.Empty);

        // Assert
        identity.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Authenticator: the core receives the caller's arguments and its result is returned")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthenticateAsync_ValidArguments_ShouldForwardToTheCore(bool accepted)
    {
        // Arrange
        var expected = accepted ? new DatabaseIdentity("svc-user") : null;
        var authenticator = new RecordingAuthenticator(expected);
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var identity = await authenticator.AuthenticateAsync("appdb", "svc-user", new byte[] { 7, 8 }, source.Token);

        // Assert
        identity.ShouldBeSameAs(expected);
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
        var authenticator = new RecordingAuthenticator(new DatabaseIdentity("svc-user"));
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
        var authenticator = new RecordingAuthenticator(new DatabaseIdentity("svc-user"));

        // Act
        var exception = await Should.ThrowAsync<ArgumentNullException>(async () =>
            await authenticator.AuthenticateAsync(database!, principal!, ReadOnlyMemory<byte>.Empty, CancellationToken.None));

        // Assert
        exception.ParamName.ShouldBe(parameter);
        authenticator.Calls.ShouldBe(0);
    }
}
