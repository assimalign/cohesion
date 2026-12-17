using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide.Web.Internal;

namespace Assimalign.Cohesion.Ide.Web.Tests;

/// <summary>
/// Exercises the HTTP document grammar with editor offsets and incomplete text.
/// </summary>
public sealed class HttpDocumentTests
{
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Select: Should expand variables and preserve body line breaks")]
    public void Select_CommentsAndVariables_ShouldExpandOnlyTheRequestedFields()
    {
        // Arrange
        const string text = "# 🚚\r\n@id = 23\r\n@header = X-Order\r\n// comment\nPOST /orders/{{id}} HTTP/2\r\n" +
            "{{header}}: order:{{id}}\r\nContent-Type: application/json\r\n\r\n{\r\n  \"id\": {{id}}\r\n}\r\n \r\n" +
            "### next\n/orders/{{id}} HTTP/1.1\n# end";

        // Act
        var results = new HttpDocument(text).Select(0, text.Length).ToArray();

        // Assert
        results.Length.ShouldBe(2);
        var first = results[0].Request.ShouldNotBeNull();
        first.Method.ShouldBe("POST");
        first.Version.ShouldBe(HttpVersion.Version20);
        first.Target.ShouldBe("/orders/23");
        first.Headers[0].Key.ShouldBe("X-Order");
        first.Headers[0].Value.ShouldBe("order:23");
        first.Body.ShouldBe("{\r\n  \"id\": 23\r\n}");
        first.Range.Start.ShouldBe(text.IndexOf("POST", StringComparison.Ordinal));
        var second = results[1].Request.ShouldNotBeNull();
        second.Method.ShouldBe("GET");
        second.Version.ShouldBe(HttpVersion.Version11);
        second.Target.ShouldBe("/orders/23");
        second.Body.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Select: Should choose a whole block or all touched blocks")]
    public void Select_CaretOrHalfOpenSelection_ShouldPreserveRequestOrder()
    {
        // Arrange
        const string text = "/one\r### second\nGET /two\nX: value\n\nbody\r\n###\r\nDELETE /three\n";
        var document = new HttpDocument(text);
        int first = text.IndexOf("###", StringComparison.Ordinal);
        int last = text.LastIndexOf("###", StringComparison.Ordinal);
        int body = text.IndexOf("body", StringComparison.Ordinal);

        // Act
        string[] Targets(int? start, int? end) => [.. document.Select(start, end).Select(pair => pair.Request!.Target)];

        // Assert
        Targets(null, null).ShouldBe(["/one"]);
        Targets(first, first).ShouldBe(["/two"]);
        Targets(body, body).ShouldBe(["/two"]);
        Targets(text.Length, text.Length).ShouldBe(["/three"]);
        Targets(1, first).ShouldBe(["/one"]);
        Targets(1, last).ShouldBe(["/one", "/two"]);
        Targets(body, text.Length).ShouldBe(["/two", "/three"]);
    }

    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Select: Invalid syntax should return a positioned error")]
    [InlineData("GET / HTTP/3", "HTTP/1.1")]
    [InlineData("GET / extra", "target")]
    [InlineData("GET /\nBad header", "header")]
    [InlineData("@id =  \nGET /{{id}}", "id")]
    [InlineData("GET /\nX: {{missing}}", "missing")]
    [InlineData("POST /\n\n{{absent}}", "absent")]
    public void Select_InvalidRequest_ShouldIdentifyTheError(string text, string expected)
    {
        // Arrange
        var document = new HttpDocument(text);

        // Act
        var error = document.Select(0, 0).Single().Error.ShouldNotBeNull();

        // Assert
        error.Severity.ShouldBe(ToolMessageSeverity.Error);
        error.Text.ShouldContain(expected);
        error.Range!.End.ShouldBe(text.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Language: Should color nonoverlapping spans and suggest names")]
    public async Task ClassifyAsync_IncompleteRequests_ShouldSupportEditingAsync()
    {
        // Arrange
        const string text = "@id = 7\n# note\n### second\nGET /{{id}}\nAccept: text/plain\nX-Key: {{id}}";
        await using var tool = new WebTool(null, TimeSpan.FromSeconds(1));
        var document = new LanguageDocument("http", text);
        var token = CancellationToken.None;

        // Act
        var spans = await tool.ClassifyAsync(document, token);
        var variables = await tool.CompleteAsync(document, text.Length - 2, token);
        var methods = await tool.CompleteAsync(document, text.IndexOf("GET", StringComparison.Ordinal), token);
        var headers = await tool.CompleteAsync(document, text.IndexOf("Accept", StringComparison.Ordinal), token);

        // Assert
        int end = 0;
        foreach (var span in spans)
        {
            span.Start.ShouldBeGreaterThanOrEqualTo(end);
            span.Length.ShouldBeGreaterThan(0);
            end = span.Start + span.Length;
        }
        spans.Select(span => text.Substring(span.Start, span.Length)).ShouldBe(
            ["@id", "7", "# note", "### second", "GET", "/", "{{id}}", "Accept", "text/plain", "X-Key", "{{id}}"]);
        spans.Select(span => span.Kind).ShouldBe([LanguageTokenKind.Variable, LanguageTokenKind.String, LanguageTokenKind.Comment,
            LanguageTokenKind.Operator, LanguageTokenKind.Keyword, LanguageTokenKind.String, LanguageTokenKind.Variable,
            LanguageTokenKind.Property, LanguageTokenKind.String, LanguageTokenKind.Property, LanguageTokenKind.Variable]);
        variables.Items.Single().Label.ShouldBe("id");
        methods.Items.ShouldContain(item => item.Label == "POST");
        headers.Items.ShouldContain(item => item.Label == "Content-Type");
        (await tool.AnalyzeAsync(document, token)).ShouldBeEmpty();
        (await tool.HoverAsync(document, 0, token)).ShouldBeNull();
    }
}
