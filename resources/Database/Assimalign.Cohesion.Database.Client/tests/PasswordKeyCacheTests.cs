using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Client.Internal;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Tests for the key that all connections of a client share.
/// </summary>
public sealed class PasswordKeyCacheTests
{
    private const string password = "correct horse battery stäple";
    private const int rounds = 600_000;

    private static readonly byte[] _salt = [.. "sixteen bytes ok"u8];

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Password key: logins at the same time and later ones share one derivation")]
    public async Task GetAsync_SameInput_ShouldDeriveOnce()
    {
        // Arrange
        var cache = new PasswordKeyCache();

        // Act
        var first = cache.GetAsync(password, _salt, rounds, CancellationToken.None);
        var second = cache.GetAsync(password, [.. _salt], rounds, CancellationToken.None);
        byte[] key = await first;
        byte[] later = await cache.GetAsync(password, _salt, rounds, CancellationToken.None);

        // Assert
        key.ShouldBe(Derive(password, _salt, rounds));
        (await second).ShouldBeSameAs(key);
        later.ShouldBeSameAs(key);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Client] - Password key: another password, salt or number of rounds has another key")]
    [InlineData("password")]
    [InlineData("salt")]
    [InlineData("rounds")]
    public async Task GetAsync_OtherInput_ShouldDeriveAgain(string changed)
    {
        // Arrange
        var cache = new PasswordKeyCache();
        byte[] first = await cache.GetAsync(password, _salt, rounds, CancellationToken.None);
        string otherPassword = changed == "password" ? password.ToUpperInvariant() : password;
        byte[] otherSalt = changed == "salt" ? _salt[..15] : _salt;
        int otherRounds = changed == "rounds" ? rounds + 1 : rounds;

        // Act
        byte[] second = await cache.GetAsync(otherPassword, otherSalt, otherRounds, CancellationToken.None);

        // Assert
        second.ShouldNotBe(first);
        second.ShouldBe(Derive(otherPassword, otherSalt, otherRounds));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Password key: a login that stops waiting does not stop the derivation")]
    public async Task GetAsync_CanceledWait_ShouldKeepTheDerivation()
    {
        // Arrange
        PasswordKeyCache cache;
        Exception? canceled;
        int attempts = 0;

        // Act: on a machine that stops for the whole derivation the wait gets a key, so it tries again.
        do
        {
            cache = new PasswordKeyCache();
            canceled = await Record.ExceptionAsync(() => cache.GetAsync(password, _salt, rounds, new CancellationToken(canceled: true)));
            attempts++;
        }
        while (canceled is null && attempts < 10);
        byte[] key = await cache.GetAsync(password, _salt, rounds, CancellationToken.None);

        // Assert
        canceled.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
        key.ShouldBe(Derive(password, _salt, rounds));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Client] - Password key: a failed derivation is not kept")]
    public async Task GetAsync_FailedDerivation_ShouldBeginAgain()
    {
        // Arrange
        var cache = new PasswordKeyCache();

        // Act: no key has less than one round.
        var first = await Should.ThrowAsync<ArgumentOutOfRangeException>(() => cache.GetAsync(password, _salt, 0, CancellationToken.None));
        var second = await Should.ThrowAsync<ArgumentOutOfRangeException>(() => cache.GetAsync(password, _salt, 0, CancellationToken.None));

        // Assert
        second.ShouldNotBeSameAs(first);
    }

    private static byte[] Derive(string text, byte[] salt, int count) => Rfc2898DeriveBytes.Pbkdf2(text, salt, count, HashAlgorithmName.SHA256, 32);
}
