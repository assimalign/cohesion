using System;
using System.Diagnostics;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Language.Internal;

namespace Assimalign.Cohesion.Database.Documents.Language.Tests;

public sealed class OqlParseDiagnosticTests
{
    [Theory(DisplayName = "Cohesion Test [Documents.Language] - Repeated bad tokens stop at the diagnostic cap")]
    [InlineData('?')]
    [InlineData('\x60')]
    public void Parse_ManyBadTokens_ShouldBoundDiagnosticsAndWork(char token)
    {
        // Arrange
        var parser = new OqlQueryParser(new QueryParserOptions { ParseMemoryLimit = 128L * 1024 * 1024 });
        string text = new(token, 200000);

        // Act
        var watch = Stopwatch.StartNew();
        var result = parser.Parse(text);
        watch.Stop();

        // Assert
        result.Diagnostics.Count().ShouldBe(256);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Language] - Unsupported constructs share the diagnostic cap")]
    public void Parse_MixedUnsupportedAndLexicalErrors_ShouldBoundTheirSum()
    {
        // Arrange
        string text = "SELECT " + string.Concat(Enumerable.Repeat("SOME ", 400)) + "`?";

        // Act
        var result = new OqlQueryParser().Parse(text);

        // Assert
        result.Diagnostics.Count().ShouldBe(256);
        result.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CK00001");
        result.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CD00002");
    }

    [Theory(DisplayName = "Cohesion Test [Documents.Language] - Diagnostics bound user text before formatting")]
    [InlineData("", "")]
    [InlineData("EXPLAIN ", "")]
    [InlineData("SELECT * FROM c LIMIT 1 ", "")]
    [InlineData("SELECT ", "() FROM c")]
    [InlineData("UPDATE c ", "")]
    public void Parse_WideWord_ShouldKeepMessagesShort(string prefix, string suffix)
    {
        // Arrange
        string word = new('a', 1024 * 1024);
        string text = prefix + word + suffix;

        // Act
        var result = new OqlQueryParser().Parse(text);

        // Assert
        result.Diagnostics.ShouldNotBeEmpty();
        foreach (var error in result.Diagnostics) { error.Message.ShouldNotBeNull().Length.ShouldBeLessThan(1000); }
    }

    [Fact(DisplayName = "Cohesion Test [Documents.Language] - A preview never splits a surrogate pair")]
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
