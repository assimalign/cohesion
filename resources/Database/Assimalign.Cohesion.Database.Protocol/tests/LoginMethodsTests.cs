using System;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Protocol.Tests;

/// <summary>
/// The bytes of the first challenge of a server that takes passwords, and of the client's answer.
/// </summary>
public sealed class LoginMethodsTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - A challenge is a count and the names in the server's order")]
    public void EncodeChallenge_TwoMethods_ShouldHaveTheseBytes()
    {
        // Act
        byte[] payload = LoginMethods.EncodeChallenge(LoginMethods.Application, LoginMethods.Password);

        // Assert
        payload.ShouldBe([0, 2, .. Text("application"), .. Text("scram-sha-256")]);
        LoginMethods.TryDecodeChallenge(payload, out string[] methods).ShouldBeTrue();
        methods.ShouldBe(["application", "scram-sha-256"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - An answer is the chosen name and the data of that method")]
    public void EncodeChoice_WithAndWithoutData_ShouldHaveTheseBytes()
    {
        // Act
        byte[] password = LoginMethods.EncodeChoice(LoginMethods.Password, "n,,n=,r=abc"u8);
        byte[] application = LoginMethods.EncodeChoice(LoginMethods.Application, []);

        // Assert
        password.ShouldBe([.. Text("scram-sha-256"), .. "n,,n=,r=abc"u8]);
        application.ShouldBe(Text("application"));
        LoginMethods.TryDecodeChoice(password, out string method, out var data).ShouldBeTrue();
        method.ShouldBe("scram-sha-256");
        data.ToArray().ShouldBe("n,,n=,r=abc"u8.ToArray());
        LoginMethods.TryDecodeChoice(application, out method, out data).ShouldBeTrue();
        method.ShouldBe("application");
        data.IsEmpty.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - A challenge has at most 16 names of at most 64 characters")]
    public void TryDecodeChallenge_Limits_ShouldBeAccepted()
    {
        // Arrange
        string[] names = [.. Enumerable.Range(0, 16).Select(number => number.ToString("x64"))];

        // Act
        bool isRead = LoginMethods.TryDecodeChallenge(LoginMethods.EncodeChallenge(names), out string[] methods);

        // Assert
        isRead.ShouldBeTrue();
        methods.ShouldBe(names);
        LoginMethods.TryDecodeChallenge(LoginMethods.EncodeChallenge([.. names, "one-more"]), out methods).ShouldBeFalse();
        methods.ShouldBeEmpty();
        LoginMethods.TryDecodeChallenge(LoginMethods.EncodeChallenge(new string('a', 65)), out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - A name of a login method has only lowercase letters, digits and hyphens")]
    [InlineData("")]
    [InlineData("SCRAM-SHA-256")]
    [InlineData("scram sha")]
    [InlineData("scram_sha")]
    [InlineData("scram,sha")]
    [InlineData("scr\u00e4m")]
    [InlineData("scram\0")]
    public void TryDecode_InvalidName_ShouldBeMalformed(string name)
    {
        // Act
        bool isChallenge = LoginMethods.TryDecodeChallenge(LoginMethods.EncodeChallenge("application", name), out string[] methods);
        bool isChoice = LoginMethods.TryDecodeChoice(LoginMethods.EncodeChoice(name, "data"u8), out string method, out var data);

        // Assert
        isChallenge.ShouldBeFalse();
        methods.ShouldBeEmpty();
        isChoice.ShouldBeFalse();
        method.ShouldBeEmpty();
        data.IsEmpty.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Protocol] - A challenge without a name, with a name twice or with other bytes is malformed")]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("0000")]
    [InlineData("0001")]
    [InlineData("0001 00000001")]
    [InlineData("0001 00000002 61")]
    [InlineData("0001 00000000")]
    [InlineData("0001 FFFFFFFF 61")]
    [InlineData("0001 7FFFFFFF 61")]
    [InlineData("0001 00000001 61 00")]
    [InlineData("0002 00000001 61")]
    [InlineData("0002 00000001 61 00000001 61")]
    [InlineData("FFFF 00000001 61")]
    public void TryDecodeChallenge_Malformed_ShouldReturnFalse(string hex)
    {
        // Act
        bool isRead = LoginMethods.TryDecodeChallenge(Convert.FromHexString(hex.Replace(" ", "")), out _);

        // Assert
        isRead.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Protocol] - Every shorter form of a challenge and of the name in an answer is malformed")]
    public void TryDecode_Truncated_ShouldReturnFalse()
    {
        // Arrange
        byte[] challenge = LoginMethods.EncodeChallenge(LoginMethods.Application, LoginMethods.Password);
        byte[] choice = LoginMethods.EncodeChoice(LoginMethods.Password, []);

        // Act
        int challenges = Enumerable.Range(0, challenge.Length).Count(length => LoginMethods.TryDecodeChallenge(challenge.AsSpan(0, length), out _));
        int choices = Enumerable.Range(0, choice.Length).Count(length => LoginMethods.TryDecodeChoice(choice.AsMemory(0, length), out _, out _));

        // Assert
        challenges.ShouldBe(0);
        choices.ShouldBe(0);
    }

    private static byte[] Text(string text) => [0, 0, 0, (byte)text.Length, .. Encoding.ASCII.GetBytes(text)];
}
