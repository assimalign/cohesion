using System;
using System.Globalization;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

public sealed class TextLuceneQueryTests
{
    [Theory(DisplayName = "Cohesion Test [Text] - Lucene: terms, joins, modifiers, phrases and groups select the intended clauses")]
    [InlineData("", "x", false)]
    [InlineData("   ", "x", false)]
    [InlineData("red blue", "blue", true)]
    [InlineData("red or blue", "or", true)]
    [InlineData("red OR blue", "or", false)]
    [InlineData("red || blue", "blue", true)]
    [InlineData("red AND blue", "red", false)]
    [InlineData("red&&blue", "blue red", true)]
    [InlineData("red AND NOT blue", "red", true)]
    [InlineData("red NOT blue", "red blue", false)]
    [InlineData("red !blue", "blue", false)]
    [InlineData("+red -blue", "red blue", false)]
    [InlineData("red -blue -green", "red green", false)]
    [InlineData("red -blue -green", "red", true)]
    [InlineData("-blue", "red", false)]
    [InlineData("NOT blue", "blue", false)]
    [InlineData("!blue -red", "green", false)]
    [InlineData("red OR blue AND green", "red", false)]
    [InlineData("red OR blue AND green", "green blue", true)]
    [InlineData("red OR (blue AND green)", "red", true)]
    [InlineData("+(red blue) -green", "blue", true)]
    [InlineData("+(red blue) -green", "blue green", false)]
    [InlineData("+red-fox", "fox", true)]
    [InlineData("\"red fox\"", "red big fox", false)]
    [InlineData("\"red fox\"", "red fox", true)]
    [InlineData("run*", "runner", true)]
    [InlineData("run*", "outrun", false)]
    [InlineData(@"run\*", "runner", false)]
    [InlineData(@"\AND", "and", true)]
    [InlineData(@"al\u0070ha", "ALPHA", true)]
    [InlineData(@"\uD801\uDC00", "𐐨", true)]
    [InlineData(@"\+red", "red", true)]
    [InlineData(@"red\ blue", "blue", true)]
    [InlineData("\"red\\\"fox\"", "red fox", true)]
    [InlineData("\"red:fox*\"", "red fox", true)]
    [InlineData("\"red:fox*\"", "red foxes", false)]
    public void ParseLucene_AcceptedClauses_MatchesIntendedDocuments(string source, string document, bool expected)
    {
        // Arrange / Act
        TextQuery query = TextQuery.ParseLucene(TextAnalyzer.Simple, source);

        // Assert
        query.Matches(TextAnalyzer.Simple.Analyze(document)).ShouldBe(expected);
        TextQuery.ParseCanonical(query.ToString()).ShouldBe(query);
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Lucene: required terms gate matches while optional clauses remain available for scoring")]
    public void ParseLucene_RequiredOptionalAndProhibited_PreservesOptionalExpression()
    {
        // Arrange
        TextAnalyzer analyzer = TextAnalyzer.Simple;
        TextQuery query = TextQuery.ParseLucene(analyzer, "+red (blue OR green) -black");
        TextQuery required = TextQuery.ParseLucene(analyzer, "+red -black");
        TextVector onlyRequired = analyzer.Analyze("red");
        TextVector both = analyzer.Analyze("red blue");

        // Act / Assert
        query.Root.Kind.ShouldBe(TextQueryKind.Optional);
        query.Root.Left.ShouldBe(required.Root);
        query.Root.Right.ShouldBe(TextQuery.ParseLucene(analyzer, "blue OR green").Root);
        query.Matches(onlyRequired).ShouldBeTrue();
        query.Matches(both).ShouldBeTrue();
        query.Matches(analyzer.Analyze("green")).ShouldBeFalse();
        query.Matches(analyzer.Analyze("red blue black")).ShouldBeFalse();
        query.Rank(both).ShouldBeGreaterThan(required.Rank(both));
        query.RankCoverDensity(both).ShouldBeGreaterThan(required.RankCoverDensity(both));
        query.Rank(onlyRequired).ShouldBe(required.Rank(onlyRequired));
        query.RankCoverDensity(onlyRequired).ShouldBe(required.RankCoverDensity(onlyRequired));
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Lucene: unsupported syntax reports the construct and zero-based UTF-16 offset")]
    [InlineData("𐐀 field:red", "field selector", 8)]
    [InlineData("field:(red OR blue)", "field selector", 5)]
    [InlineData("red~2", "fuzzy term", 3)]
    [InlineData("\"red fox\"~3", "phrase proximity", 9)]
    [InlineData("red^2", "boost", 3)]
    [InlineData("(a b)^2", "boost", 5)]
    [InlineData("[a TO z]", "range", 0)]
    [InlineData("a {b TO z}", "range", 2)]
    [InlineData("/r.d/", "regular expression", 0)]
    [InlineData("red /fo.*/", "regular expression", 4)]
    [InlineData("r?d", "wildcard ?", 1)]
    [InlineData("r*d", "wildcard *", 1)]
    [InlineData("*red", "wildcard *", 0)]
    [InlineData("red**", "wildcard *", 3)]
    [InlineData("\"red fox\"*", "phrase wildcard", 9)]
    [InlineData("*:*", "wildcard *", 0)]
    [InlineData("value>=3", "comparison", 5)]
    [InlineData("<200", "comparison", 0)]
    [InlineData("size=4", "comparison", 4)]
    [InlineData("ab|cd", "single Boolean symbol", 2)]
    [InlineData("ab&cd", "single Boolean symbol", 2)]
    public void ParseLucene_UnsupportedSyntax_ReportsConstructAndOffset(string source, string construct, int offset)
    {
        // Arrange / Act
        TextException error = Should.Throw<TextException>(() => TextQuery.ParseLucene(TextAnalyzer.Simple, source));

        // Assert
        error.Code.ShouldBe(TextErrorCode.UnsupportedQueryConstruct);
        error.Position.ShouldBe(offset);
        error.Message.ShouldContain(construct, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Lucene: escaping reserved punctuation suppresses its query-string meaning")]
    [InlineData(':')]
    [InlineData('~')]
    [InlineData('^')]
    [InlineData('[')]
    [InlineData(']')]
    [InlineData('{')]
    [InlineData('}')]
    [InlineData('/')]
    [InlineData('?')]
    [InlineData('*')]
    [InlineData('+')]
    [InlineData('-')]
    [InlineData('!')]
    [InlineData('\\')]
    [InlineData('"')]
    [InlineData('(')]
    [InlineData(')')]
    [InlineData('>')]
    [InlineData('<')]
    [InlineData('=')]
    [InlineData('&')]
    [InlineData('|')]
    public void ParseLucene_EscapedPunctuation_AnalyzesItWithinTheTerm(char punctuation)
    {
        // Arrange
        string input = "red\\" + punctuation + "blue";

        // Act
        TextQuery query = TextQuery.ParseLucene(TextAnalyzer.Simple, input);

        // Assert
        query.ShouldBe(TextQuery.ParseLucene(TextAnalyzer.Simple, "red OR blue"));
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Lucene: malformed clauses report syntax at the offending UTF-16 position")]
    [InlineData("xx\\", 2)]
    [InlineData("\"red", 0)]
    [InlineData("(", 1)]
    [InlineData("()", 1)]
    [InlineData("red)", 3)]
    [InlineData("AND blue", 0)]
    [InlineData("red OR", 6)]
    [InlineData("red && || blue", 7)]
    [InlineData("red AND (blue OR)", 16)]
    [InlineData("+-red", 1)]
    [InlineData(@"a\u123", 1)]
    [InlineData(@"a\u0fz1", 1)]
    public void ParseLucene_MalformedInput_ReportsSyntaxOffset(string source, int offset)
    {
        // Arrange / Act
        TextException error = Should.Throw<TextException>(() => TextQuery.ParseLucene(TextAnalyzer.Simple, source));

        // Assert
        error.Code.ShouldBe(TextErrorCode.QuerySyntax);
        error.Position.ShouldBe(offset);
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Lucene: analyzer identity and uppercase syntax are invariant across process cultures")]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    [InlineData("el-GR")]
    public void ParseLucene_CultureAndUnicode_UsesAnalyzerFolding(string culture)
    {
        // Arrange
        CultureInfo saved = CultureInfo.CurrentCulture, savedUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            TextAnalyzer analyzer = TextAnalyzer.English;

            // Act
            TextQuery query = TextQuery.ParseLucene(analyzer, "+\"IOTA and Σ\" RUNNERS* -BAD");

            // Assert
            query.Matches(analyzer.Analyze("iota an ς")).ShouldBeTrue();
            query.Matches(analyzer.Analyze("iota ς")).ShouldBeFalse();
            query.Matches(analyzer.Analyze("iota an ς bad")).ShouldBeFalse();
            query.Root.Right!.Text.ShouldBe("runner");
            query.Root.Right.IsPrefix.ShouldBeTrue();
            TextQuery.ParseLucene(analyzer, "the or a").ShouldBe(TextQuery.Empty);
            TextQuery.ParseLucene(analyzer, "fox the AND owl").ShouldBe(TextQuery.ParseLucene(analyzer, "+fox +owl"));
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
            CultureInfo.CurrentUICulture = savedUi;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Lucene: nested groups accept the exact bound and refuse excessive nesting before exhaustion")]
    public void ParseLucene_DeepGroups_EnforcesNestingLimit()
    {
        // Arrange
        const int limit = TextQuery.MaxNesting;
        string boundary = new string('(', limit) + "fox" + new string(')', limit);
        string excessive = new string('(', 200000) + "fox" + new string(')', 200000);

        // Act / Assert
        TextQuery.ParseLucene(TextAnalyzer.Simple, boundary).Matches(TextAnalyzer.Simple.Analyze("fox")).ShouldBeTrue();
        TextException error = Should.Throw<TextException>(() => TextQuery.ParseLucene(TextAnalyzer.Simple, excessive));
        error.Code.ShouldBe(TextErrorCode.QueryTooDeep);
        error.Position.ShouldBe(limit);
    }
}
