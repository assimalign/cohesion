using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;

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
    public void BuildExactKeys_Fix3NumericWorkspace_ShouldCoverAllocatedBuffers()
    {
        // Arrange: resolve the private generator before measuring its execution.
        for (int i = 0; i < 16; i++) { GraphRecordCodec.Key(1L); }
        long charge = 0;
        Action<long> reserve = bytes => charge += bytes;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        // The regression copies use the formerly shared extraction generator.
        var factory = typeof(GraphStore).GetMethod("BuildExactKeys", flags) ?? typeof(GraphStore).GetMethod("PropertyKeys", flags)!;
        object?[] arguments = factory.Name == "BuildExactKeys" ? [1L, 1UL, reserve]
            : [new GraphRecord(3, 1000), 1L, 1UL, CancellationToken.None, reserve, null];
        for (int i = 0; i < 8; i++)
        {
            var warm = (IEnumerable<IndexKey>)factory.Invoke(null, arguments)!;
            foreach (var key in warm) { GC.KeepAlive(key); }
        }
        charge = 0;
        var sequence = (IEnumerable<IndexKey>)factory.Invoke(null, arguments)!;
        using var iterator = sequence.GetEnumerator();
        long before = GC.GetAllocatedBytesForCurrentThread();
        // Act.
        bool found = iterator.MoveNext();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // Assert.
        found.ShouldBeTrue();
        iterator.Current.Length.ShouldBe(17);
        allocated.ShouldBeGreaterThan(0);
        charge.ShouldBeGreaterThanOrEqualTo(allocated);
        _output.WriteLine($"GRAPH_NUMERIC_WORKSPACE|charge={charge}|allocated={allocated}");
    }
}
