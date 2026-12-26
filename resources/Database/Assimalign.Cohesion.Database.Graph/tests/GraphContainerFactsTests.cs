using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphContainerFactsTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Container facts: Should know the size of a retained list until its last owner lets go")]
    public void Measure_RetainedList_ShouldBeKnownUntilItIsReleased()
    {
        // Arrange
        var memory = new GraphQueryMemory(1024 * 1024);
        using var first = new GraphMemoryOwner(memory);
        using var second = new GraphMemoryOwner(memory);
        var list = Numbers(100);
        int size = GraphCompositeEncoding.Measure(list);

        // Act / Assert: a list that nobody retains can change, so its size is not kept.
        GraphCompositeEncoding.Measure(list, memory: memory).ShouldBe(size);
        memory.TryGetSize(list, entities: false, out _).ShouldBeFalse();
        first.RetainValue(list, CancellationToken.None);
        second.RetainValue(new object?[] { list }, CancellationToken.None);
        memory.TryGetSize(list, entities: false, out _).ShouldBeFalse();
        GraphCompositeEncoding.Measure(list, memory: memory).ShouldBe(size);
        memory.TryGetSize(list, entities: false, out var known).ShouldBeTrue();
        known.ShouldBe(new(size, 101, 1));
        first.Dispose();
        memory.TryGetSize(list, entities: false, out _).ShouldBeTrue();
        second.Dispose();
        memory.TryGetSize(list, entities: false, out _).ShouldBeFalse();
        memory.RetainedBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Container facts: Should keep the size of a list of nodes in process and on the wire apart")]
    public void Measure_NodesInProcessAndOnTheWire_ShouldKeepBothSizes()
    {
        // Arrange
        var memory = new GraphQueryMemory(1024 * 1024);
        using var owner = new GraphMemoryOwner(memory);
        object?[] list = Enumerable.Range(1, 40).Select(i => (object?)Node(i)).ToArray();
        int inProcess = GraphCompositeEncoding.Measure(list);
        int wire = GraphCompositeEncoding.Measure(list, entities: true);
        owner.RetainValue(list, CancellationToken.None);

        // Act / Assert
        wire.ShouldBeGreaterThan(inProcess);
        GraphCompositeEncoding.Measure(list, memory: memory).ShouldBe(inProcess);
        memory.TryGetSize(list, entities: true, out _).ShouldBeFalse();
        GraphCompositeEncoding.Measure(list, entities: true, memory).ShouldBe(wire);
        memory.TryGetSize(list, entities: false, out var known).ShouldBeTrue();
        known.ShouldBe(new(inProcess, 41, 1));
        memory.TryGetSize(list, entities: true, out known).ShouldBeTrue();
        known.ShouldBe(new(wire, 41, 1));
        GraphCompositeEncoding.Measure(new object?[] { list, 1L }, memory: memory).ShouldBe(GraphCompositeEncoding.Measure(new object?[] { list, 1L }));
        GraphCompositeEncoding.Measure(new object?[] { list, 1L }, entities: true, memory)
            .ShouldBe(GraphCompositeEncoding.Measure(new object?[] { list, 1L }, entities: true));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Container facts: Should know the hash code of a retained list until its last owner lets go")]
    public void GetHashCode_RetainedList_ShouldBeKnownUntilItIsReleased()
    {
        // Arrange
        var memory = new GraphQueryMemory(1024 * 1024);
        var comparer = new GraphValueComparer(memory);
        using var owner = new GraphMemoryOwner(memory);
        var list = Numbers(100);
        int code = GraphValueComparer.Instance.GetHashCode(list);

        // Act / Assert
        comparer.GetHashCode(list).ShouldBe(code);
        memory.TryGetHash(list, out _).ShouldBeFalse();
        owner.RetainValue(list, CancellationToken.None);
        comparer.GetHashCode(list).ShouldBe(code);
        memory.TryGetHash(list, out var known).ShouldBeTrue();
        known.ShouldBe((code, 101));
        GraphCompositeEncoding.Measure(list, memory: memory);
        memory.TryGetHash(list, out known).ShouldBeTrue();
        known.ShouldBe((code, 101));
        memory.TryGetSize(list, entities: false, out _).ShouldBeTrue();
        owner.ReleaseValue(list);
        memory.TryGetHash(list, out _).ShouldBeFalse();
        memory.TryGetSize(list, entities: false, out _).ShouldBeFalse();
        memory.RetainedBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Container facts: Should keep nothing about a short list")]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public void Measure_ShortList_ShouldNotBeKept(int count, bool kept)
    {
        // Arrange
        var memory = new GraphQueryMemory(1024 * 1024);
        using var owner = new GraphMemoryOwner(memory);
        var list = Numbers(count);
        owner.RetainValue(list, CancellationToken.None);

        // Act
        GraphCompositeEncoding.Measure(list, memory: memory);
        new GraphValueComparer(memory).GetHashCode(list);

        // Assert
        memory.TryGetSize(list, entities: false, out _).ShouldBe(kept);
        memory.TryGetHash(list, out _).ShouldBe(kept);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Container facts: Should add up the depth of known lists inside known lists")]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void Measure_KnownListsInsideKnownLists_ShouldKeepTheDepthBound(int depth, bool accepted)
    {
        // Arrange: each measured list knows the one below it, and the lowest one is a level deep.
        var memory = new GraphQueryMemory(1024 * 1024);
        using var owner = new GraphMemoryOwner(memory);
        object value = Numbers(40);
        owner.RetainValue(value, CancellationToken.None);
        GraphCompositeEncoding.Measure(value, memory: memory);
        for (int level = 1; level < depth - 1; level++)
        {
            value = new object?[] { value };
            owner.RetainValue(value, CancellationToken.None);
            if (level % 20 == 0) { GraphCompositeEncoding.Measure(value, memory: memory); }
        }
        value = new object?[] { value };

        // Act
        object measured = Size(value, entities: false, memory);

        // Assert
        measured.ShouldBe(Size(value, entities: false, null));
        (measured is int).ShouldBe(accepted);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Container facts: Should keep a list's own depth beside a deeper one")]
    [InlineData(true)]
    [InlineData(false)]
    public void Measure_DeepAndFlatListTogether_ShouldKeepEachDepth(bool deepFirst)
    {
        // Arrange
        var memory = new GraphQueryMemory(1024 * 1024);
        using var owner = new GraphMemoryOwner(memory);
        var flat = Numbers(40);
        object?[] deep = Numbers(40);
        for (int level = 1; level < 30; level++) { deep = [deep]; }
        object?[] both = deepFirst ? [deep, flat] : [flat, deep];
        owner.RetainValue(both, CancellationToken.None);

        // Act
        GraphCompositeEncoding.Measure(both, memory: memory);

        // Assert
        memory.TryGetSize(flat, entities: false, out var known).ShouldBeTrue();
        known.Depth.ShouldBe(1);
        memory.TryGetSize(deep, entities: false, out known).ShouldBeTrue();
        known.Depth.ShouldBe(30);
        memory.TryGetSize(both, entities: false, out known).ShouldBeTrue();
        known.Depth.ShouldBe(31);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Container facts: Should forget a list whose retention is refused")]
    public void RetainValue_Refused_ShouldKeepTheFactsOfTheOtherOwner()
    {
        // Arrange
        var memory = new GraphQueryMemory(32 * 1024);
        using var owner = new GraphMemoryOwner(memory);
        var list = Numbers(100);
        owner.RetainValue(list, CancellationToken.None);
        GraphCompositeEncoding.Measure(list, memory: memory);
        long retained = memory.RetainedBytes;

        // Act
        Should.Throw<GraphPlanningException>(() => owner.RetainValue(new object?[] { new string('x', 64 * 1024), list }, CancellationToken.None));

        // Assert
        memory.RetainedBytes.ShouldBe(retained);
        memory.TryGetSize(list, entities: false, out _).ShouldBeTrue();
        owner.ReleaseValue(list);
        memory.TryGetSize(list, entities: false, out _).ShouldBeFalse();
        memory.RetainedBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Container facts: Should measure and hash any value as a full walk does")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Measure_RandomValues_ShouldEqualAFullWalk(int seed)
    {
        // Arrange: each new value holds earlier ones, some of them retained, so known parts occur at every depth.
        var random = new Random(seed);
        var memory = new GraphQueryMemory(long.MaxValue);
        var comparer = new GraphValueComparer(memory);
        using var owner = new GraphMemoryOwner(memory);
        var pool = new List<object?> { 1L, 2.0, 3m, "text", null, true, (byte)4, new byte[] { 1, 2 }, Node(7), Numbers(40), Numbers(5) };
        int refused = 0;
        int known = 0;

        // Act / Assert
        for (int i = 0; i < 600; i++)
        {
            object?[] parts = Enumerable.Range(0, random.Next(4) == 0 ? 40 : random.Next(1, 4))
                .Select(_ => pool[random.Next(3) == 0 ? random.Next(pool.Count) : Math.Max(0, pool.Count - 1 - random.Next(6))]).ToArray();
            object value = random.Next(3) == 0
                ? Enumerable.Range(0, parts.Length).ToDictionary(part => "key" + part, part => parts[part])
                : parts;
            bool entities = random.Next(2) == 0;
            object expected = Size(value, entities, null);
            object actual = Size(value, entities, memory);
            actual.ShouldBe(expected, $"seed={seed}; value={i}");
            if (expected is string) { refused++; continue; }
            comparer.GetHashCode(value).ShouldBe(GraphValueComparer.Instance.GetHashCode(value), $"seed={seed}; value={i}");
            if (random.Next(2) == 0) { owner.RetainValue(value, CancellationToken.None); }
            Size(value, entities, memory).ShouldBe(expected, $"seed={seed}; value={i}");
            comparer.GetHashCode(value).ShouldBe(GraphValueComparer.Instance.GetHashCode(value), $"seed={seed}; value={i}");
            memory.TryGetHash(value, out _).ShouldBe(memory.TryGetSize(value, entities, out _));
            if (memory.TryGetSize(value, entities, out _)) { known++; }
            pool.Add(value);
        }
        refused.ShouldBeGreaterThan(20);
        known.ShouldBeGreaterThan(50);
        owner.Dispose();
        memory.RetainedBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Grouping equality: Should take one list or map as equal to itself without reading it")]
    [InlineData(true, 0)]
    [InlineData(false, 2)]
    public void Equal_SameMap_ShouldReadItOnlyOutsideGrouping(bool grouping, int reads)
    {
        // Arrange
        var map = new CountingMap();

        // Act
        bool? equal = GraphCompositeValues.Equal(new object?[] { map, 1L }, new object?[] { map, 1L }, grouping);

        // Assert
        equal.ShouldBe(true);
        map.Reads.ShouldBe(reads);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Order keys: Should share a list that holds no map and copy one that does")]
    public void Prepare_List_ShouldCopyOnlyAroundMaps()
    {
        // Arrange
        var plain = new object?[] { 1L, new object?[] { "a", null }, 2L };
        var inner = new object?[] { new Dictionary<string, object?> { ["b"] = 2L, ["a"] = plain } };
        var mixed = new object?[] { plain, 3L, inner, plain };

        // Act
        var kept = GraphOrderComparer.Prepare(plain);
        var copied = GraphOrderComparer.Prepare(mixed).ShouldBeOfType<object?[]>();

        // Assert
        kept.ShouldBeSameAs(plain);
        copied.ShouldNotBeSameAs(mixed);
        copied.Length.ShouldBe(4);
        copied[0].ShouldBeSameAs(plain);
        copied[1].ShouldBe(3L);
        copied[3].ShouldBeSameAs(plain);
        var map = copied[2].ShouldBeOfType<object?[]>().ShouldHaveSingleItem().ShouldBeOfType<GraphOrderComparer.PreparedMap>();
        map.Keys.ShouldBe(["a", "b"]);
        map.Values[0].ShouldBeSameAs(plain);
        mixed[2].ShouldBeSameAs(inner);
        inner[0].ShouldBeOfType<Dictionary<string, object?>>();
    }

    private sealed class CountingMap : IReadOnlyDictionary<string, object?>
    {
        private readonly Dictionary<string, object?> _values = new() { ["a"] = 1L };

        internal int Reads { get; private set; }

        public int Count => _values.Count;
        public IEnumerable<string> Keys => _values.Keys;
        public IEnumerable<object?> Values => _values.Values;
        public object? this[string key]
        {
            get { Reads++; return _values[key]; }
        }

        public bool ContainsKey(string key) => _values.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => _values.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            Reads++;
            return _values.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static object?[] Numbers(int count) => Enumerable.Range(0, count).Select(i => (object?)(long)i).ToArray();

    private static GraphNode Node(int id) => new(new((ulong)id), ["Person"], new Dictionary<string, object?> { ["name"] = "Person " + id });

    private static object Size(object value, bool entities, GraphQueryMemory? memory)
    {
        try { return GraphCompositeEncoding.Measure(value, entities, memory); }
        catch (DatabaseTypeException error) { return error.Message; }
    }
}
