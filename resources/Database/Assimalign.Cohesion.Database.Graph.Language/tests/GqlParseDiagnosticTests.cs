using System;
using System.Diagnostics;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public sealed class GqlParseDiagnosticTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Repeated bad tokens stop at the diagnostic cap")]
    [InlineData('?')]
    [InlineData('\x60')]
    public void Parse_ManyBadTokens_ShouldBoundDiagnosticsAndWork(char token)
    {
        // Arrange
        var parser = new GqlQueryParser(new QueryParserOptions { ParseMemoryLimit = 128L * 1024 * 1024 });
        string text = new(token, 200000);

        // Act
        var watch = Stopwatch.StartNew();
        var result = parser.Parse(text);
        watch.Stop();

        // Assert
        result.Diagnostics.Count().ShouldBe(256);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Diagnostics bound user text before formatting")]
    [InlineData("", "")]
    [InlineData("EXPLAIN ", "")]
    [InlineData("RETURN 1 ", "")]
    [InlineData("SHOW ", "")]
    [InlineData("RETURN ", "()")]
    [InlineData("RETURN {", ": 1, ", ": 2}")]
    public void Parse_WideWord_ShouldKeepMessagesShort(string prefix, string suffix, string? repeat = null)
    {
        // Arrange
        string word = new('a', 1024 * 1024);
        string text = prefix + word + suffix + (repeat is null ? "" : word + repeat);

        // Act
        var result = new GqlQueryParser().Parse(text);

        // Assert
        result.Diagnostics.ShouldNotBeEmpty();
        foreach (var error in result.Diagnostics) { error.Message.ShouldNotBeNull().Length.ShouldBeLessThan(1000); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - A preview never splits a surrogate pair")]
    public void Preview_SupplementaryLetterAtBoundary_ShouldKeepCompleteScalars()
    {
        // Arrange
        string prefix = new('a', 127);

        // Act
        string preview = ParseMemory.Preview(prefix + "\U00010428");

        // Assert
        preview.ShouldBe(prefix + "...");
        ParseMemory.Preview(prefix + "b").ShouldBe(prefix + "b");
    }
}
