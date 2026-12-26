using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// What a kept plan remembers about the parameters of the planning it comes from.
/// </summary>
public sealed class GraphParameterKindTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Statement cache: Should give one kind only to values that planning treats alike (#1538)")]
    public void Of_ValuesOfOneKind_ShouldAnswerPlanningAlike()
    {
        // Arrange
        const int depths = 6;
        var random = new Random(1538);
        var answers = new Dictionary<GraphParameterKind, string>();
        int repeated = 0;

        // Act / Assert
        for (int i = 0; i < 20_000; i++)
        {
            var value = GraphCompositeValues.Snapshot(Create(random, 0));
            string answer = string.Concat(Enumerable.Range(0, depths).Select(accesses =>
                (GraphValueExpressions.MayContain(value, accesses) ? "c" : "-") + (GraphValueExpressions.ScalarValue(value, accesses) ? "s" : "-")));
            var kind = GraphParameterKind.Of(value, captured: true);
            kind.HasType(value).ShouldBeTrue();
            if (answers.TryAdd(kind, answer)) { continue; }
            answers[kind].ShouldBe(answer);
            repeated++;
        }
        repeated.ShouldBeGreaterThan(1000);
        answers.Values.Distinct().Count().ShouldBeGreaterThan(10);
    }

    private static object? Create(Random random, int depth)
    {
        int count = random.Next(0, 3);
        return random.Next(0, depth < 4 ? 12 : 7) switch
        {
            0 => null,
            1 => 1L,
            2 => "a",
            3 => (byte)1,
            4 => 1u,
            5 => 1ul,
            6 => (ushort)1,
            7 or 8 or 9 => Enumerable.Range(0, count).Select(_ => Create(random, depth + 1)).ToArray(),
            _ => Enumerable.Range(0, count).ToDictionary(key => "k" + key, _ => Create(random, depth + 1)),
        };
    }
}
