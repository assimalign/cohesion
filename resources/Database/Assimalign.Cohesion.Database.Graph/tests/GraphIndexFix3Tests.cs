using System;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphIndexFix3Tests
{
    private readonly ITestOutputHelper _output;
    public GraphIndexFix3Tests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Graph] - Long exact keys encode only their beginning (#1808)")]
    public void Key_Fix3LongString_ShouldEncodeOnlyItsBeginning()
    {
        // Arrange
        string text = new('x', 1024 * 1024);
        string control = new('x', 400);
        for (int i = 0; i < 8; i++) { GraphRecordCodec.Key(control); }
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act.
        var key = GraphRecordCodec.Key(text);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert.
        _output.WriteLine($"GRAPH_KEY|allocated={allocated}");
        allocated.ShouldBeLessThan(16 * 1024);
        key.ShouldBe(GraphRecordCodec.Key(control));
        GC.KeepAlive(text);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - An exact key is the encoding of the longest beginning that fits")]
    [InlineData("x", 337, 1014)]
    [InlineData("\0", 253, 1015)]
    [InlineData("\u4100", 337, 1014)]
    [InlineData("\u4142", 506, 1015)]
    [InlineData("\U0001F600", 202, 1013)]
    public void Key_LongString_ShouldCutBeforeTheFirstCharacterThatDoesNotFit(string character, int characters, int length)
    {
        // Arrange
        string fits = string.Concat(Enumerable.Repeat(character, characters));

        // Act
        var key = GraphRecordCodec.Key(fits);
        var longer = GraphRecordCodec.Key(fits + character);
        var different = GraphRecordCodec.Key(string.Concat(Enumerable.Repeat(character, characters - 1)));

        // Assert
        key.Length.ShouldBe(length);
        GraphRecordCodec.KeyLength(fits).ShouldBe(length);
        GraphRecordCodec.KeyLength(fits + character).ShouldBe(length);
        longer.ShouldBe(key);
        different.ShouldNotBe(key);
        different.CompareTo(key).ShouldBeLessThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text keys reserve before yielding their fixed-size encoding (#1808)")]
    public void Keys_Fix3TextString_ShouldChargeBeforeYielding()
    {
        // Arrange.
        long charge = 0;
        int count = 0;
        // Act / Assert: trigram extraction walks UTF-16 directly and never copies the string.
        foreach (var key in GraphTextTrigrams.Keys("abcdef", CancellationToken.None, bytes => charge += bytes))
        {
            count++;
            charge.ShouldBeGreaterThanOrEqualTo(128 + count * 256);
            key.Length.ShouldBe(9);
        }
        count.ShouldBe(4);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Exact numeric extraction reserves every temporary encoding buffer (#1808)")]
    public void BuildExactKey_Number_ShouldReserveAllocatedBuffers()
    {
        // Arrange
        object value = 1L;
        long charge = 0;
        Action<long> reserve = bytes => charge += bytes;
        for (int i = 0; i < 16; i++) { GraphStore.BuildExactKey(value, 1, reserve); }
        charge = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        var key = GraphStore.BuildExactKey(value, 1, reserve);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        key.Length.ShouldBe(17);
        allocated.ShouldBeGreaterThan(0);
        charge.ShouldBeGreaterThanOrEqualTo(allocated);
        _output.WriteLine($"GRAPH_NUMERIC_WORKSPACE|charge={charge}|allocated={allocated}");
    }
}
