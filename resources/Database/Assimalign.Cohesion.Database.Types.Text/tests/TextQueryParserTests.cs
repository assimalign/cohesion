using System;
using System.Globalization;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

public sealed class TextQueryParserTests
{
    [Theory(DisplayName = "Cohesion Test [Text] - Query readers preserve PostgreSQL results and diagnostics across cultures")]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    [InlineData("el-GR")]
    public void Parse_EntryPointOracle_MatchesCanonicalQueriesAndRefusals(string culture)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            VerifyQueries("QueryPostgres17.tsv", 1736);
            VerifyQueries("QueryDeparturePostgres17.tsv", 384);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Query readers reproduce byte, distance, repetition and stack edges")]
    public void Parse_LimitOracle_EnforcesInputBoundariesAndRetainsEveryOccurrence()
    {
        int count = 0;
        foreach (string?[] row in QueryOracle.Read("QueryLimitPostgres17.tsv"))
        {
            string id = row[0]!;
            string function = row[1]!;
            string input = QueryLimitInput.Expand(row[3]!);
            Func<TextQuery> parse = () => Parse(function, row[2] == "english", input);

            if (row[4] is string encoded)
            {
                CheckValue(parse(), QueryLimitInput.DecodeResult(encoded), id);
            }
            else if (row[5] == "XX000" && input.Length < TextQuery.MaxNesting)
            {
                CheckValue(parse(), new string('!', input.Length - 3) + "'fox'", id);
            }
            else
            {
                CheckError(parse, row[5]!, id);
            }

            count++;
        }

        count.ShouldBe(257);
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Query syntax diagnostics identify the offending UTF-16 offset")]
    [InlineData("cat & | dog", 6, TextErrorCode.QuerySyntax)]
    [InlineData("cat:AX", 5, TextErrorCode.QuerySyntax)]
    [InlineData("𐐀 <16385> dog", 3, TextErrorCode.InvalidQueryDistance)]
    [InlineData("('unterminated", 14, TextErrorCode.QuerySyntax)]
    [InlineData("fox\\", 3, TextErrorCode.QuerySyntax)]
    public void Parse_InvalidOperatorInput_ReportsPositionAndCode(string input, int position, TextErrorCode code)
    {
        var failure = Should.Throw<TextException>(() => TextQuery.Parse(TextAnalyzer.Simple, input));
        failure.Code.ShouldBe(code);
        failure.Position.ShouldBe(position);
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Query grouping has a fixed inclusive nesting budget")]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_ParenthesisNesting_AcceptsBoundaryAndRefusesNextLevel(bool literal)
    {
        string valid = new string('(', TextQuery.MaxNesting) + "fox" + new string(')', TextQuery.MaxNesting);
        Func<string, TextQuery> parse = literal ? TextQuery.ParseLiteral : text => TextQuery.Parse(TextAnalyzer.Simple, text);
        parse(valid).ToString().ShouldBe("'fox'");
        var failure = Should.Throw<TextException>(() => parse("(" + valid + ")"));
        failure.Code.ShouldBe(TextErrorCode.QueryTooDeep);
        failure.Position.ShouldBe(TextQuery.MaxNesting);
    }

    private static void VerifyQueries(string fixture, int expectedCount)
    {
        int count = 0;
        foreach (string?[] row in QueryOracle.Read(fixture))
        {
            string function = row[1]!;
            bool english = row[2] == "english";
            string key = row[0] + "/" + function + "/" + row[2];
            Func<TextQuery> parse = () => Parse(function, english, row[3]!);
            if (row[5] is string state)
            {
                CheckError(parse, state, key);
            }
            else
            {
                string observed = row[4]!;
                string? departure = QueryDepartureCases.Expected(row[0]!, function, english, row[3]!);
                if (departure is not null)
                {
                    departure.ShouldNotBe(observed, key);
                }

                CheckValue(parse(), departure ?? observed, key);
            }

            count++;
        }

        count.ShouldBe(expectedCount);
    }

    private static TextQuery Parse(string function, bool english, string input)
    {
        var analyzer = english ? TextAnalyzer.English : TextAnalyzer.Simple;
        return function switch
        {
            "tsquery" => TextQuery.ParseLiteral(input),
            "to_tsquery" => TextQuery.Parse(analyzer, input),
            "plainto_tsquery" => TextQuery.ParsePlain(analyzer, input),
            "phraseto_tsquery" => TextQuery.ParsePhrase(analyzer, input),
            "websearch_to_tsquery" => TextQuery.ParseWeb(analyzer, input),
            _ => throw new FormatException(function)
        };
    }

    private static void CheckValue(TextQuery parsed, string expected, string id)
    {
        string actual = parsed.ToString();
        actual.ShouldBe(expected, id);
        TextQuery restored = TextQuery.ParseCanonical(actual);
        restored.ShouldBe(parsed, id);
        restored.GetHashCode().ShouldBe(parsed.GetHashCode(), id);
    }

    private static void CheckError(Func<TextQuery> parse, string state, string id)
    {
        var error = Should.Throw<TextException>(() => parse(), id);
        error.Code.ShouldBe(state switch
        {
            "42601" => TextErrorCode.QuerySyntax,
            "22023" => TextErrorCode.InvalidQueryDistance,
            "54000" => TextErrorCode.QueryTooLarge,
            "54001" or "XX000" => TextErrorCode.QueryTooDeep,
            _ => throw new FormatException(state)
        }, id);
    }
}
