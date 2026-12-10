using System;
using System.Globalization;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

public sealed class TextQueryAllocationTests
{
    private readonly ITestOutputHelper _output;

    public TextQueryAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Allocation: five-round query reader, match and rank bounds")]
    [InlineData("operator", 26_100)]
    [InlineData("plain", 56_300)]
    [InlineData("phrase", 56_300)]
    [InlineData("web", 44_000)]
    [InlineData("lucene", 71_000)]
    [InlineData("match", 2_300)]
    [InlineData("rank", 880)]
    [InlineData("cover", 16_600)]
    public void Query_RepeatedTerms_BoundsMinimumAllocatedBytes(string operation, int limit)
    {
        // Arrange
        TextAnalyzer analyzer = TextAnalyzer.English;
        string document = string.Concat(Enumerable.Repeat("quick foxes the brown fox ", 32));
        string syntax = string.Join(" | ", Enumerable.Repeat("(quick <-> fox:*)", 32));
        string web = string.Join(" OR ", Enumerable.Repeat("\"quick fox\" -owl", 32));
        string lucene = string.Join(" OR ", Enumerable.Repeat("(+quick fox*)", 32));
        TextQuery query = TextQuery.Parse(analyzer, "(quick <-> fox:*) | brown");
        TextVector vector = analyzer.Analyze(document);
        Action action = operation switch
        {
            "operator" => () => TextQuery.Parse(analyzer, syntax),
            "plain" => () => TextQuery.ParsePlain(analyzer, document),
            "phrase" => () => TextQuery.ParsePhrase(analyzer, document),
            "web" => () => TextQuery.ParseWeb(analyzer, web),
            "lucene" => () => TextQuery.ParseLucene(analyzer, lucene),
            "match" => () => query.Matches(vector),
            "rank" => () => query.Rank(vector),
            "cover" => () => query.RankCoverDensity(vector),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        // Act
        long minimum = MeasureMinimum(action);

        // Assert
        _output.WriteLine($"{operation}: {minimum} bytes");
        minimum.ShouldBeLessThanOrEqualTo(limit);
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Allocation: cover scans reuse storage across 5,000 positions")]
    [InlineData(TextQueryKind.And, 772_200)]
    [InlineData(TextQueryKind.Or, 772_200)]
    [InlineData(TextQueryKind.Phrase, 777_900)]
    public void RankCoverDensity_TwentyTermsAcrossFiveThousandPositions_BoundsMinimumAllocatedBytes(TextQueryKind kind, int limit)
    {
        // Arrange
        const int termCount = 20, repetitions = 250;
        var lexemes = new TextLexeme[termCount];
        TextQueryNode? root = null;
        for (int i = 0; i < termCount; i++)
        {
            string term = "term" + i.ToString(CultureInfo.InvariantCulture);
            var positions = new TextPosition[repetitions];
            for (int j = 0; j < repetitions; j++)
            {
                positions[j] = TextPosition.Create(1 + i + j * termCount);
            }

            lexemes[i] = TextLexeme.Create(term, positions);
            TextQueryNode operand = TextQueryNode.Create(term);
            root = root is null ? operand : TextQueryNode.Create(kind, root, operand);
        }

        TextVector vector = TextVector.Create(lexemes);
        TextQuery query = TextQuery.Create(root!);

        // Act
        long minimum = MeasureMinimum(() => query.RankCoverDensity(vector));

        // Assert
        _output.WriteLine($"{kind} over 5,000 positions: {minimum} bytes");
        minimum.ShouldBeLessThanOrEqualTo(limit);
    }

    private static long MeasureMinimum(Action action)
    {
        action();
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            action();
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return minimum;
    }
}
