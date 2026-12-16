using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.IdentityHub.Tests;

/// <summary>
/// A redirect URI is where an authorization code is sent, so what it may be is a security rule.
/// </summary>
public class IdentityAppRedirectTests
{
    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should accept https and loopback http for every platform")]
    [InlineData("https://orders.example/signin")]
    [InlineData("https://orders.example:8443/signin?tenant=a")]
    [InlineData("http://localhost/callback")]
    [InlineData("http://localhost:5173/callback")]
    [InlineData("http://127.0.0.1:7000/callback")]
    [InlineData("http://[::1]:7000/callback")]
    public void Constructor_WithHttpsOrLoopbackHttp_ShouldCreateForEveryPlatform(string uri)
    {
        // Act
        IdentityAppRedirect web = IdentityAppRedirect.Web(uri);
        IdentityAppRedirect singlePage = IdentityAppRedirect.SinglePage(uri);
        IdentityAppRedirect native = IdentityAppRedirect.Native(uri);

        // Assert
        web.Uri.ShouldBe(uri);
        web.Platform.ShouldBe(IdentityAppPlatform.Web);
        singlePage.Platform.ShouldBe(IdentityAppPlatform.SinglePage);
        native.Platform.ShouldBe(IdentityAppPlatform.Native);
        web.ToString().ShouldBe(uri);
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should refuse http to a host that is not loopback")]
    [InlineData("http://orders.example/signin")]
    [InlineData("http://loopback/callback")]
    [InlineData("http://192.168.1.10/callback")]
    [InlineData("http://localhost.example/callback")]
    [InlineData("http://localhost./callback")]
    public void Constructor_WithHttpToARemoteHost_ShouldThrowArgumentException(string uri)
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityAppRedirect.Web(uri));

        // Assert
        exception.ParamName.ShouldBe("uri");
        IdentityAppRedirect.TryCreate(uri, IdentityAppPlatform.Web, out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should refuse a wildcard, a fragment, user information, and a relative or malformed URI")]
    [InlineData("")]
    [InlineData("https://*.orders.example/signin")]
    [InlineData("https://orders.example/*")]
    [InlineData("https://orders.example/signin#token")]
    [InlineData("https://user:password@orders.example/signin")]
    [InlineData("/signin")]
    [InlineData("orders.example/signin")]
    [InlineData("https://orders.example/sign in")]
    [InlineData("https://órdenes.example/signin")]
    [InlineData("https:///signin")]
    [InlineData("https:/orders.example/signin")]
    [InlineData("https://@orders.example/signin")]
    [InlineData("https://orders.example\\@attacker.example/signin")]
    [InlineData("https://orders.example/<signin>")]
    [InlineData("https://orders.example/sign|in")]
    public void Constructor_WithAUriOutsideTheRules_ShouldThrowArgumentException(string uri)
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityAppRedirect.Native(uri));

        // Assert
        exception.ParamName.ShouldBe("uri");
        IdentityAppRedirect.TryCreate(uri, IdentityAppPlatform.Native, out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should accept a private-use scheme for a native application only")]
    [InlineData("com.example.orders:/callback")]
    [InlineData("com.example.orders://callback")]
    public void Constructor_WithAPrivateUseScheme_ShouldCreateForNativeOnly(string uri)
    {
        // Act
        IdentityAppRedirect native = IdentityAppRedirect.Native(uri);

        // Assert
        native.Uri.ShouldBe(uri);
        Should.Throw<ArgumentException>(() => IdentityAppRedirect.Web(uri));
        Should.Throw<ArgumentException>(() => IdentityAppRedirect.SinglePage(uri));
    }

    [Theory(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should refuse a scheme that is not a reversed domain name, even for a native application")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("myapp://callback")]
    [InlineData("ftp://orders.example/signin")]
    public void Constructor_WithASchemeThatHoldsNoDot_ShouldThrowArgumentException(string uri)
    {
        // Act
        ArgumentException exception = Should.Throw<ArgumentException>(() => IdentityAppRedirect.Native(uri));

        // Assert
        exception.ParamName.ShouldBe("uri");
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should refuse a null URI and an undefined platform")]
    public void Constructor_WithANullUriOrAnUndefinedPlatform_ShouldThrow()
    {
        // Act
        ArgumentNullException nullUri = Should.Throw<ArgumentNullException>(() => IdentityAppRedirect.Web(null!));
        ArgumentOutOfRangeException none = Should.Throw<ArgumentOutOfRangeException>(
            () => new IdentityAppRedirect("https://orders.example/signin", IdentityAppPlatform.None));
        ArgumentOutOfRangeException undefined = Should.Throw<ArgumentOutOfRangeException>(
            () => new IdentityAppRedirect("https://orders.example/signin", (IdentityAppPlatform)42));

        // Assert
        nullUri.ParamName.ShouldBe("uri");
        none.ParamName.ShouldBe("platform");
        undefined.ParamName.ShouldBe("platform");
        IdentityAppRedirect.TryCreate(null, IdentityAppPlatform.Web, out _).ShouldBeFalse();
        IdentityAppRedirect.TryCreate("https://orders.example/signin", IdentityAppPlatform.None, out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should accept the longest redirect URI and refuse one longer")]
    public void Constructor_AtTheLengthLimit_ShouldAcceptTheLimitAndRefuseBeyondIt()
    {
        // Arrange
        const string prefix = "https://orders.example/";
        string longest = prefix + new string('a', IdentityAppRedirect.MaxLength - prefix.Length);
        string tooLong = longest + "a";

        // Act
        bool atLimit = IdentityAppRedirect.TryCreate(longest, IdentityAppPlatform.Web, out IdentityAppRedirect redirect);
        bool beyond = IdentityAppRedirect.TryCreate(tooLong, IdentityAppPlatform.Web, out _);

        // Assert
        IdentityAppRedirect.MaxLength.ShouldBe(512);
        atLimit.ShouldBeTrue();
        redirect.Uri.ShouldBe(longest);
        beyond.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Constructor: Should keep the URI exactly as written")]
    public void Constructor_WithAUriANormalizerWouldChange_ShouldKeepItAsWritten()
    {
        // Arrange: a parser would lower the host's case and drop the default port.
        const string uri = "https://Orders.Example:443/SignIn";

        // Act
        IdentityAppRedirect redirect = IdentityAppRedirect.Web(uri);

        // Assert
        redirect.Uri.ShouldBe(uri);
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Equals: Should compare the URI exactly and the platform")]
    public void Equals_WithTheSameUriAndPlatform_ShouldBeEqual()
    {
        // Arrange
        IdentityAppRedirect redirect = IdentityAppRedirect.Web("https://orders.example/signin");

        // Act
        bool same = redirect == IdentityAppRedirect.Web("https://orders.example/signin");
        bool otherCase = redirect == IdentityAppRedirect.Web("https://orders.example/SignIn");
        bool otherPlatform = redirect == IdentityAppRedirect.SinglePage("https://orders.example/signin");

        // Assert
        same.ShouldBeTrue();
        otherCase.ShouldBeFalse();
        otherPlatform.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [IdentityHub] - Default: Should hold no URI")]
    public void Default_ShouldHoldNoUri()
    {
        // Act
        IdentityAppRedirect redirect = default;

        // Assert
        redirect.Uri.ShouldBeNull();
        redirect.Platform.ShouldBe(IdentityAppPlatform.None);
        redirect.ToString().ShouldBeEmpty();
    }
}
