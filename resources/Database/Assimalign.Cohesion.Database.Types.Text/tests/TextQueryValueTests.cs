using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Text.Tests;

public sealed class TextQueryValueTests
{
    [Fact(DisplayName = "Cohesion Test [Text] - Query values: explicit trees round-trip across randomized spellings, flags and grouping")]
    public void Create_SeededExplicitExpressions_RoundTripsWithEqualHashCodes()
    {
        // Arrange
        var random = new Random(162627);
        string[] words = ["a", "A", "ſo", "𐐀", "e\u0301", "two words", "'quoted'", "a\\b", "\\", "a\nb", "<?>", "a:b", "\t"];

        // Act / Assert
        for (int sample = 0; sample < 1000; sample++)
        {
            TextQueryNode root = Generate(5);
            TextQuery query = TextQuery.Create(root);
            string rendered = query.ToString();
            TextQuery restored = TextQuery.ParseCanonical(rendered);
            restored.ShouldBe(query);
            restored.Root.ShouldBe(root);
            restored.GetHashCode().ShouldBe(query.GetHashCode());
            restored.ToString().ShouldBe(rendered);
        }

        TextQueryNode Generate(int depth)
        {
            if (depth == 0 || random.Next(4) == 0)
            {
                return TextQueryNode.Create(words[random.Next(words.Length)], (TextWeightMask)random.Next(16), random.Next(2) == 0);
            }
            var kind = (TextQueryKind)random.Next((int)TextQueryKind.Not, 1 + (int)TextQueryKind.Optional);
            TextQueryNode left = Generate(depth - 1);
            return kind == TextQueryKind.Not ? TextQueryNode.Create(kind, left)
                : TextQueryNode.Create(kind, left, Generate(depth - 1), kind == TextQueryKind.Phrase ? random.Next(0, 16385) : 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Query values: ordered structure distinguishes weights, spelling, operators and optionality")]
    public void Equals_ExplicitNodes_PreservesOrderFlagsAndOptionalClauses()
    {
        // Arrange
        var a = TextQueryNode.Create("a");
        var b = TextQueryNode.Create("b");
        var ab = TextQueryNode.Create(TextQueryKind.And, a, b);

        // Act / Assert
        a.ShouldNotBe(TextQueryNode.Create("A"));
        a.ShouldNotBe(TextQueryNode.Create("a", TextWeightMask.A));
        a.ShouldNotBe(TextQueryNode.Create("a", isPrefix: true));
        ab.ShouldNotBe(TextQueryNode.Create(TextQueryKind.And, b, a));
        ab.ShouldNotBe(TextQueryNode.Create(TextQueryKind.Optional, a, b));
        ab.ShouldNotBe(TextQueryNode.Create(TextQueryKind.Phrase, a, b, 0));
        TextQuery.Create(TextQueryNode.Empty).ShouldBeSameAs(TextQuery.Empty);
        TextQueryNode.Create(TextQueryKind.And, ab, a).ShouldBe(
            TextQueryNode.Create(TextQueryKind.And, a, TextQueryNode.Create(TextQueryKind.And, b, a)));
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Query values: invalid operands and nonsensical operator arities fail at construction")]
    public void Create_InvalidOperandOrOperator_RefusesAtFactory()
    {
        var leaf = TextQueryNode.Create("x");
        Should.Throw<TextException>(() => TextQueryNode.Create("\uD800")).Code.ShouldBe(TextErrorCode.InvalidUnicode);
        Should.Throw<TextException>(() => TextQueryNode.Create("a\0b")).Code.ShouldBe(TextErrorCode.InvalidLexeme);
        Should.Throw<TextException>(() => TextQueryNode.Create(new string('x', 2047))).Code.ShouldBe(TextErrorCode.QueryTooLarge);
        Should.Throw<ArgumentOutOfRangeException>(() => TextQueryNode.Create("x", (TextWeightMask)16));
        Should.Throw<ArgumentException>(() => TextQueryNode.Create(TextQueryKind.Not, leaf, leaf)).ParamName.ShouldBe("right");
        Should.Throw<ArgumentException>(() => TextQueryNode.Create(TextQueryKind.And, leaf)).ParamName.ShouldBe("right");
        Should.Throw<TextException>(() => TextQueryNode.Create(TextQueryKind.Or, TextQueryNode.Empty, leaf)).Code.ShouldBe(TextErrorCode.QuerySyntax);
        Should.Throw<TextException>(() => TextQueryNode.Create(TextQueryKind.Phrase, leaf, leaf, -1)).Code.ShouldBe(TextErrorCode.InvalidQueryDistance);
        Should.Throw<TextException>(() => TextQueryNode.Create(TextQueryKind.Phrase, leaf, leaf, 16385)).Code.ShouldBe(TextErrorCode.InvalidQueryDistance);
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Query values: maximum unary depth is safe for construction, render, equality, hash, match and both ranks")]
    public void Create_MaximumDepth_ExecutesAllValueOperationsWithoutCallStackGrowth()
    {
        // Arrange
        TextQueryNode node = TextQueryNode.Create("fox");
        for (int depth = 0; depth < TextQuery.MaxNesting; depth++) { node = TextQueryNode.Create(TextQueryKind.Not, node); }
        var query = TextQuery.Create(node);
        var vector = TextAnalyzer.Simple.Analyze("fox");

        // Act
        TextQuery copy = TextQuery.ParseCanonical(query.ToString());

        // Assert
        query.Equals(copy).ShouldBeTrue();
        query.GetHashCode().ShouldBe(copy.GetHashCode());
        query.Matches(vector).ShouldBeTrue();
        float.IsFinite(query.Rank(vector)).ShouldBeTrue();
        float.IsFinite(query.RankCoverDensity(vector)).ShouldBeTrue();
        Should.Throw<TextException>(() => TextQueryNode.Create(TextQueryKind.Not, node)).Code.ShouldBe(TextErrorCode.QueryTooDeep);
        Should.Throw<TextException>(() => TextQuery.ParseCanonical(new string('!', 200000) + "fox")).Code.ShouldBe(TextErrorCode.QueryTooDeep);
    }

    [Fact(DisplayName = "Cohesion Test [Text] - Query values: rendering a wide balanced boolean group preserves its structural identity")]
    public void ParseCanonical_WideAssociativeGroup_PreservesValueAndHash()
    {
        // Arrange a shared subtree whose canonical form is one wide associative group.
        TextQueryNode group = TextQueryNode.Create("x");
        for (int i = 0; i < 14; i++) { group = TextQueryNode.Create(TextQueryKind.Or, group, group); }
        TextQuery wide = TextQuery.Create(group);

        // Act
        TextQuery copy = TextQuery.ParseCanonical(wide.ToString());

        // Assert
        copy.Equals(wide).ShouldBeTrue();
        copy.GetHashCode().ShouldBe(wide.GetHashCode());
    }
}
