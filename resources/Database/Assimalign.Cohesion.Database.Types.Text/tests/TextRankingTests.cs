using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

public sealed class TextRankingTests
{
    private readonly ITestOutputHelper _output;

    public TextRankingTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Text] - Ranking: document scores and weight refusals agree with PostgreSQL 17.11")]
    [InlineData(false)]
    [InlineData(true)]
    public void Rank_Postgres17Grid_StaysWithinSinglePrecisionTolerance(bool coverDensity)
    {
        // Arrange
        int bitsColumn = coverDensity ? 10 : 6;
        string function = coverDensity ? "ts_rank_cd" : "ts_rank";
        var vectors = new Dictionary<string, TextVector>(StringComparer.Ordinal);
        var queries = new Dictionary<string, TextQuery>(StringComparer.Ordinal);
        int successes = 0, refused = 0, sqlOnly = 0, exact = 0;
        double largest = 0;
        string worst = "";

        foreach (string?[] row in QueryOracle.Read("QueryRankPostgres17.tsv"))
        {
            // SQL array dimensions and null elements are checked by the future SQL adapter.
            if (row[0] is "weight-edge/multidimensional" or "weight-edge/null" or "weight-edge/extra-null")
            {
                sqlOnly++;
                continue;
            }

            if (!vectors.TryGetValue(row[1]!, out TextVector? vector))
            {
                vectors.Add(row[1]!, vector = QueryOracle.Vector(row[1]!));
            }

            if (!queries.TryGetValue(row[2]!, out TextQuery? query))
            {
                queries.Add(row[2]!, query = TextQuery.ParseLiteral(row[2]!));
            }

            float[]? weights = row[3] is string literal ? ParseWeights(literal) : null;
            var normalization = (TextRankNormalization)int.Parse(row[4]!, CultureInfo.InvariantCulture);

            // Act / Assert
            float Score()
            {
                if (weights is null)
                {
                    return coverDensity ? query.RankCoverDensity(vector, normalization) : query.Rank(vector, normalization);
                }
                return coverDensity ? query.RankCoverDensity(vector, weights, normalization) : query.Rank(vector, weights, normalization);
            }
            if (row[bitsColumn + 1] is not null)
            {
                Should.Throw<TextException>(() => Score()).Code.ShouldBe(TextErrorCode.InvalidRankWeights, row[0]);
                refused++;
                continue;
            }

            uint bits = uint.Parse(row[bitsColumn]!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            float expected = BitConverter.UInt32BitsToSingle(bits);
            float actual = Score();
            if (row[0] == "normalization-edge/64")
            {
                actual.ShouldBe(coverDensity ? query.RankCoverDensity(vector) : query.Rank(vector), row[0]);
            }
            double delta = Math.Abs((double)actual - expected);
            float.IsFinite(actual).ShouldBeTrue(row[0]);
            delta.ShouldBeLessThanOrEqualTo(1e-6, $"{row[0]}: expected {expected:R}, got {actual:R}");
            if (delta > largest)
            {
                largest = delta;
                worst = row[0]!;
            }

            if (BitConverter.SingleToUInt32Bits(actual) == bits) { exact++; }
            successes++;
        }

        (successes, refused, sqlOnly).ShouldBe((3608, 4, 3));
        _output.WriteLine($"{function}: {successes} scores, {refused} refusals, {sqlOnly} SQL-only rows; {exact} bit-exact; max |error| {largest:R} {worst}");
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Ranking: a matching optional clause earns a score on both document-local functions")]
    public void Rank_LuceneOptionalTerm_IncreasesBothScoresWhenPresent()
    {
        // Arrange
        TextQuery query = TextQuery.ParseLucene(TextAnalyzer.Simple, "+alpha beta");
        TextVector required = TextAnalyzer.Simple.Analyze("alpha");
        TextVector both = TextAnalyzer.Simple.Analyze("alpha beta");

        // Act / Assert
        query.Matches(required).ShouldBeTrue();
        query.Matches(both).ShouldBeTrue();
        query.Rank(both).ShouldBeGreaterThan(query.Rank(required));
        query.RankCoverDensity(both).ShouldBeGreaterThan(query.RankCoverDensity(required));
    }

    private static float[] ParseWeights(string literal)
    {
        // A SQL lower bound changes the indices, leaving the D, C, B, A order intact.
        string elements = literal[(literal.IndexOf('{') + 1)..^1];
        if (elements.Length == 0) { return Array.Empty<float>(); }
        return elements.Split(',').Select(value => float.Parse(value, CultureInfo.InvariantCulture)).ToArray();
    }
}
