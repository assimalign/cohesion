using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide.Web.Internal;

namespace Assimalign.Cohesion.Ide.Web.Tests;

/// <summary>
/// Exercises destination restrictions, redaction and bounded response rendering.
/// </summary>
public sealed class LocalHttpTests
{
    private static readonly string[] _endpoints = ["https://[::1]:4443", "http://127.0.0.1:8080", "http://192.0.2.1:8080"];

    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Resolve: Should pin each URL to its advertised listener")]
    [InlineData("/orders/7?q=a", "http://127.0.0.1:8080/orders/7?q=a")]
    [InlineData("https://localhost:4443/", "https://[::1]:4443/")]
    [InlineData("http://localhost:8080/test", "http://127.0.0.1:8080/test")]
    [InlineData("https://[::1]:4443/", "https://[::1]:4443/")]
    [InlineData("http://127.0.0.1:8080/test", "http://127.0.0.1:8080/test")]
    public void Resolve_AdvertisedTarget_ShouldUseLoopbackOnly(string target, string expected)
    {
        LocalHttp.Resolve(_endpoints, target)!.AbsoluteUri.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Resolve: Should refuse unadvertised or non-local destinations")]
    [InlineData("http://192.0.2.1:8080/")]
    [InlineData("http://localhost:8081/")]
    [InlineData("http://[::1]:8080/")]
    [InlineData("http://example.org:8080/")]
    [InlineData("http://user@127.0.0.1:8080/")]
    [InlineData("https://127.0.0.1:8080/")]
    [InlineData("file:///orders")]
    [InlineData("//example.org")]
    [InlineData("/\\example.org")]
    [InlineData("orders/42")]
    public void Resolve_UnsupportedTarget_ShouldRefuse(string target)
    {
        LocalHttp.Resolve(_endpoints, target).ShouldBeNull();
        LocalHttp.Resolve(["http://192.0.2.1:8080"], "/").ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Run: Parse failures should stop without revealing headers")]
    public async Task RunAsync_BadHeader_ShouldRedactAndStopEvenWhenContinuingAsync()
    {
        // Arrange
        const string text = "GET /\nContent-Length: private-value\n###\nGET /{{other}}";

        // Act
        var panel = await RequestRunner.RunAsync(new("http", text, "app", 0, text.Length, true), _endpoints, CancellationToken.None);

        // Assert
        var message = panel.Views.Single().ShouldBeOfType<MessagesView>().Items.Single();
        message.Text.ShouldNotContain("private-value");
        message.Range.ShouldBe(new TextRange(0, text.IndexOf("\n###", StringComparison.Ordinal)));
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Response: Should honor charset, limit and binary content")]
    public async Task ReadBodyAsync_TextAndBinary_ShouldBoundDisplayAndCountBytesAsync()
    {
        // Arrange
        const int limit = 1024 * 1024;
        using var content = new StringContent("café", Encoding.Latin1, "text/plain");
        using var legacy = new ByteArrayContent([0x80]);
        legacy.Headers.ContentType = new("text/plain") { CharSet = "windows-1252" };
        using var binary = new ByteArrayContent([1, 2, 3]);
        binary.Headers.ContentType = new("image/png");
        using var large = new StringContent(new string('x', limit + 8));
        using var pretty = new StringContent("[1,2]", Encoding.UTF8, "application/problem+json");

        // Act
        var latin = await RequestRunner.ReadBodyAsync(content, CancellationToken.None);
        var euro = await RequestRunner.ReadBodyAsync(legacy, CancellationToken.None);
        var image = await RequestRunner.ReadBodyAsync(binary, CancellationToken.None);
        var cut = await RequestRunner.ReadBodyAsync(large, CancellationToken.None);
        var json = await RequestRunner.ReadBodyAsync(pretty, CancellationToken.None);

        // Assert
        latin.View.Text.ShouldBe("café");
        latin.Size.ShouldBe(4);
        euro.View.Text.ShouldBe("€");
        image.View.Text.ShouldBe("3 bytes of image/png");
        cut.Truncated.ShouldBeTrue();
        cut.Size.ShouldBe(limit + 8);
        cut.View.Text.Length.ShouldBe(limit);
        json.View.Text.ReplaceLineEndings("\n").ShouldBe("[\n  1,\n  2\n]");
        json.Size.ShouldBe(5);
    }
}
