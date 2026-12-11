using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

public sealed class TextQueryMatchTests
{
    private readonly ITestOutputHelper _output;

    public TextQueryMatchTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Match: every literal vector and query agrees with PostgreSQL 17.11")]
    public void Matches_OracleLiteralPairs_ReturnsServerTruth()
    {
        // Arrange
        int count = 0;
        foreach (string?[] row in QueryOracle.Read("QueryMatchPostgres17.tsv"))
        {
            TextVector vector = QueryOracle.Vector(row[3]!);
            TextQuery query = TextQuery.ParseLiteral(row[2]!);

            // Act
            bool matched = query.Matches(vector);

            // Assert
            row[6].ShouldBeNull(row[0]);
            matched.ShouldBe(bool.Parse(row[5]!), row[0]);
            count++;
        }

        count.ShouldBeGreaterThan(900);
        _output.WriteLine($"Verified {count} server comparisons.");
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Match: generated vectors and operators agree with exhaustive position assignments")]
    public void Matches_SeededQueries_EqualsBruteForceMatcher()
    {
        // Arrange
        var random = new Random(162607);
        string[] words = ["a", "ax", "ay", "b", "ba", "c", "𐐨"];
        for (int trial = 0; trial < 2200; trial++)
        {
            var lexemes = new List<TextLexeme>();
            foreach (string word in words)
            {
                if (random.Next(3) == 0) { continue; }
                var positions = new List<TextPosition>();
                int count = random.Next(6);
                for (int j = 0; j < count; j++)
                {
                    positions.Add(TextPosition.Create(random.Next(1, 13), (TextWeight)random.Next(4)));
                }

                lexemes.Add(TextLexeme.Create(word, positions));
            }

            TextVector vector = TextVector.Create(lexemes);
            TextQueryNode root = RandomNode(random, words, 5);
            TextQuery query = TextQuery.Create(root);

            // Act
            bool actual = query.Matches(vector);

            // Assert
            actual.ShouldBe(TextQueryBruteForce.Matches(vector, root), $"trial {trial}, {query}, {VectorText.Format(vector)}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Match: seeded deep and wide Boolean queries agree with independent truth folds")]
    public void Matches_DeepAndWideTrees_EqualsBooleanFold()
    {
        // Arrange
        var random = new Random(162608);
        TextVector vector = QueryOracle.Vector("present:1 absentprefix:2A");
        TextQueryNode hit = TextQueryNode.Create("present");
        TextQueryNode miss = TextQueryNode.Create("absent");
        TextQueryNode deep = hit;
        bool expected = true;
        for (int i = 0; i < 4096; i++)
        {
            bool next = random.Next(2) == 0;
            TextQueryNode leaf = next ? hit : miss;
            bool and = random.Next(2) == 0;
            bool append = random.Next(2) == 0;
            TextQueryKind kind = and ? TextQueryKind.And : TextQueryKind.Or;
            deep = TextQueryNode.Create(kind, append ? deep : leaf, append ? leaf : deep);
            expected = and ? expected && next : expected || next;
        }

        // Act / Assert
        TextQuery.Create(deep).Matches(vector).ShouldBe(expected);

        // Every operand in this alternating AND/OR tree is visited. Each AND
        // subtree is true and a false left branch forces evaluation of both OR arms.
        TextQueryNode wide = hit;
        for (int depth = 0; depth < 11; depth++)
        {
            wide = TextQueryNode.Create(TextQueryKind.And,
                TextQueryNode.Create(TextQueryKind.Or, miss, wide),
                TextQueryNode.Create(TextQueryKind.Or, miss, wide));
        }

        TextQuery.Create(wide).Matches(vector).ShouldBeTrue();

        // A chain of unary operators always reaches its deepest operand.
        for (int depth = 0; depth < 4096; depth++) { hit = TextQueryNode.Create(TextQueryKind.Not, hit); }
        TextQuery.Create(hit).Matches(vector).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Match: long phrase trees agree with naive enumeration of every starting position")]
    public void Matches_DeepAndBalancedPhrases_EqualsEveryPositionAssignment()
    {
        // Arrange a phrase, including repeated lexemes at distance zero. Keep the
        // same sequence of start-to-start distances in both parenthesizations.
        var random = new Random(162609);
        string[] words = ["red", "blue", "green"];
        var operands = new TextQueryNode[2048];
        var offsets = new int[operands.Length];
        var lexemes = new List<TextLexeme>();
        for (int i = 0; i < operands.Length; i++)
        {
            operands[i] = TextQueryNode.Create(words[random.Next(words.Length)]);
            if (i > 0) { offsets[i] = offsets[i - 1] + (random.Next(80) == 0 ? 1 : 0); }
            lexemes.Add(TextLexeme.Create(operands[i].Text!, [TextPosition.Create(2 + offsets[i])]));
        }

        TextVector complete = TextVector.Create(lexemes);
        TextVector sparse = TextVector.Create(complete.Lexemes.Select(l =>
            TextLexeme.Create(l.Text, l.Positions.Where(p => random.Next(4) != 0))));
        TextQueryNode deep = operands[0];
        for (int i = 1; i < operands.Length; i++)
        {
            deep = TextQueryNode.Create(TextQueryKind.Phrase, deep, operands[i], offsets[i] - offsets[i - 1]);
        }

        TextQueryNode balanced = BalancedPhrase(0, operands.Length);
        foreach (TextVector vector in new[] { complete, sparse })
        {
            // Assign the first lexeme each potential document position. Consecutive
            // phrase distances determine every remaining assignment without a join.
            bool expected = false;
            for (int start = 1; start <= 2 + offsets[^1] && !expected; start++)
            {
                expected = operands.Select((term, i) => vector.Lexemes.Any(l => l.Text == term.Text
                    && l.Positions.Any(p => p.Position == start + offsets[i]))).All(found => found);
            }

            // Act / Assert
            TextQuery.Create(deep).Matches(vector).ShouldBe(expected);
            TextQuery.Create(balanced).Matches(vector).ShouldBe(expected);
        }

        TextQueryNode BalancedPhrase(int first, int length)
        {
            if (length == 1) { return operands[first]; }
            int half = length / 2;
            int split = first + half;
            return TextQueryNode.Create(TextQueryKind.Phrase, BalancedPhrase(first, half),
                BalancedPhrase(split, length - half), offsets[split] - offsets[split - 1]);
        }
    }

    private static TextQueryNode RandomNode(Random random, string[] words, int depth)
    {
        if (depth == 0 || random.Next(4) == 0)
        {
            return TextQueryNode.Create(words[random.Next(words.Length)],
                (TextWeightMask)(random.Next(2) == 0 ? 0 : random.Next(1, 16)), random.Next(3) == 0);
        }

        TextQueryNode left = RandomNode(random, words, depth - 1);
        int operation = random.Next(6);
        if (operation == 0) { return TextQueryNode.Create(TextQueryKind.Not, left); }
        TextQueryKind kind = operation switch
        {
            1 => TextQueryKind.And,
            2 => TextQueryKind.Or,
            3 => TextQueryKind.Optional,
            _ => TextQueryKind.Phrase,
        };
        TextQueryNode right = RandomNode(random, words, depth - 1);
        return kind == TextQueryKind.Phrase
            ? TextQueryNode.Create(kind, left, right, random.Next(4))
            : TextQueryNode.Create(kind, left, right);
    }
}
