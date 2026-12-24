using System;
using System.Globalization;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Language.Tests;

public sealed class GqlParseMemoryLimitTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Language] - Parse memory must be positive")]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonpositiveLimit_ShouldRefuse(long limit)
    {
        // Arrange
        var options = new QueryParserOptions { ParseMemoryLimit = limit };

        // Act
        var error = Should.Throw<ArgumentOutOfRangeException>(() => new GqlQueryParser(options));

        // Assert
        error.ParamName.ShouldBe("options");
        error.ActualValue.ShouldBe(limit);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - The captured parse limit includes the last byte")]
    public void Parse_ExactLimit_ShouldRefuseOneByteLessAtTheLastToken()
    {
        // Arrange
        const string text = "RETURN\n1";
        var options = new QueryParserOptions();
        options.ParseMemoryLimit.ShouldBe(64L * 1024 * 1024);
        options.ParseMemoryLimit = 3992;
        var parser = new GqlQueryParser(options);
        options.ParseMemoryLimit--;

        // Act
        var accepted = parser.Parse(text);
        var refused = new GqlQueryParser(options).Parse(text);

        // Assert
        accepted.Diagnostics.ShouldBeEmpty();
        Check(refused, 3992 - 1, 7, 8, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - An oversized source reports its first non-comment token")]
    public void Parse_SourceAloneTooLarge_ShouldSkipComments()
    {
        // Arrange
        var parser = new GqlQueryParser(new QueryParserOptions { ParseMemoryLimit = 300 });
        string text = "-- note\r\n/* x */\nRETURN " + new string('a', 100);

        // Act
        var refused = parser.Parse(text);

        // Assert
        Check(refused, 300, 17, 23, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Wide tokens are charged before copying and the parser can be reused")]
    public void Parse_WideLiteral_ShouldReleaseTokensAndParseAgain()
    {
        // Arrange
        var parser = new GqlQueryParser(new QueryParserOptions { ParseMemoryLimit = 6000 });
        string text = "RETURN '" + new string('a', 1000) + "'";

        // Act
        var refused = parser.Parse(text);
        var next = parser.Parse("RETURN 1");

        // Assert
        Check(refused, 6000, 7, text.Length, 1);
        next.Diagnostics.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Language] - Clauses share one parse allowance")]
    public void Parse_SeveralClauses_ShouldShareLimit()
    {
        // Arrange
        var parser = new GqlQueryParser(new QueryParserOptions { ParseMemoryLimit = 6072 });
        const string text = "RETURN 1 AS a";

        // Act
        var one = parser.Parse(text);
        var two = parser.Parse(text + " UNION ALL " + text);

        // Assert
        one.Diagnostics.ShouldBeEmpty();
        two.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05034");
    }

    private static void Check(QueryStatement statement, long limit, int start, int end, int line)
    {
        var error = statement.Diagnostics.ShouldHaveSingleItem();
        error.Code.ShouldBe("CG05034");
        error.Message.ShouldNotBeNull().ShouldContain(limit.ToString(CultureInfo.CurrentCulture), Case.Sensitive);
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        error.Location.ShouldBe(DiagnosticLocation.Absolute);
        error.Start.ShouldBe(start);
        error.End.ShouldBe(end);
        error.Line.ShouldBe(line);
    }
}
