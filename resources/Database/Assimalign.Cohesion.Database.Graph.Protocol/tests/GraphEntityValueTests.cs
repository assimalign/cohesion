using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Protocol.Tests;

public sealed class GraphEntityValueTests
{
    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should keep the identity, label order and property types of a node")]
    public void Decode_NodeInListAndMap_ShouldKeepEveryPart()
    {
        // Arrange
        var node = new GraphNode(new(ulong.MaxValue), ["Person", "", "é\0"], Properties());
        var value = new object?[] { node, new Dictionary<string, object?> { ["n"] = node }, new object?[] { new object?[] { node } }, null };

        // Act
        var list = GraphValueCodec.Decode(Encode(value)).ShouldBeOfType<object?[]>();

        // Assert
        list.Length.ShouldBe(4);
        list[3].ShouldBeNull();
        var map = list[1].ShouldBeAssignableTo<IReadOnlyDictionary<string, object?>>();
        var nested = list[2].ShouldBeOfType<object?[]>().ShouldHaveSingleItem().ShouldBeOfType<object?[]>();
        foreach (object? item in new[] { list[0], map!["n"], nested.ShouldHaveSingleItem() }) { ShouldMatch(item.ShouldBeOfType<GraphNode>(), node); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should keep the identity, end points, type and properties of a relationship")]
    public void Decode_Relationship_ShouldKeepEveryPart()
    {
        // Arrange
        var typed = new GraphRelationship(new(7), "KNOWS_é", new(ulong.MaxValue), new(1), Properties());
        var empty = new GraphRelationship(new(8), "", new(3), new(3), new Dictionary<string, object?>());

        // Act
        var list = GraphValueCodec.Decode(Encode(new object?[] { typed, empty })).ShouldBeOfType<object?[]>();

        // Assert
        list.Length.ShouldBe(2);
        ShouldMatch(list[0].ShouldBeOfType<GraphRelationship>(), typed);
        ShouldMatch(list[1].ShouldBeOfType<GraphRelationship>(), empty);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should keep the node order and stored directions of a path")]
    public void Decode_Path_ShouldKeepOrderAndDirections()
    {
        // Arrange: the second relationship is stored against the direction of travel.
        var path = Path(3);
        var single = new GraphPath([Node(9)], []);

        // Act
        var list = GraphValueCodec.Decode(Encode(new object?[] { path, single })).ShouldBeOfType<object?[]>();

        // Assert
        list.Length.ShouldBe(2);
        foreach (var (actual, expected) in new[] { (list[0].ShouldBeOfType<GraphPath>(), path), (list[1].ShouldBeOfType<GraphPath>(), single) })
        {
            actual.Nodes.Count.ShouldBe(expected.Nodes.Count);
            actual.Relationships.Count.ShouldBe(expected.Relationships.Count);
            for (int i = 0; i < expected.Nodes.Count; i++) { ShouldMatch(actual.Nodes[i], expected.Nodes[i]); }
            for (int i = 0; i < expected.Relationships.Count; i++) { ShouldMatch(actual.Relationships[i], expected.Relationships[i]); }
        }
        list[0].ShouldBeOfType<GraphPath>().Relationships.Select(item => (item.From.Value, item.To.Value)).ShouldBe([(1UL, 2UL), (3UL, 2UL)]);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should measure the size of the encoded bytes")]
    public void Measure_Entities_ShouldEqualEncodedLength()
    {
        // Arrange
        object?[] values = [Node(1), new GraphNode(new(2), ["A", "é"], Properties()),
            new GraphRelationship(new(3), "T", new(1), new(2), Properties()), Path(1), Path(5),
            new object?[] { Node(1), Path(2), 1L }, new Dictionary<string, object?> { ["é"] = Path(2) }];

        // Act / Assert
        foreach (var value in values) { GraphValueEncoding.Measure<GraphEncodingMessages>(value, entities: true).ShouldBe(Encode(value).Length); }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should refuse an entity in a request")]
    public void Encode_RequestEntity_ShouldRefuseInBothDirections()
    {
        // Arrange
        var relationship = new GraphRelationship(new(3), "T", new(1), new(2), new Dictionary<string, object?>());

        // Act / Assert
        foreach (object value in new object[] { Node(1), relationship, Path(2), new object?[] { Node(1) }, new Dictionary<string, object?> { ["n"] = relationship } })
        {
            Should.Throw<DatabaseTypeException>(() => GraphValueCodec.Encode(value));
            byte[] payload = Encode(value);
            GraphValueCodec.Decode(payload).ShouldNotBeNull();
            Should.Throw<ProtocolException>(() => GraphValueEncoding.Decode<GraphEncodingMessages>(payload));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should count an entity as one value at its own depth")]
    public void Encode_EntityBounds_ShouldCountOneValue()
    {
        // Arrange
        var node = Node(1);
        object? deepest = node;
        for (int i = 0; i < GraphValueCodec.MaxDepth; i++) { deepest = new object?[] { deepest }; }
        object?[] most = Enumerable.Repeat<object?>(node, GraphValueCodec.MaxValueCount - 1).ToArray();

        // Act / Assert: the list itself is the remaining value.
        GraphValueCodec.Decode(Encode(deepest)).ShouldNotBeNull();
        GraphValueCodec.Decode(Encode(most)).ShouldBeOfType<object?[]>().Length.ShouldBe(most.Length);
        Should.Throw<DatabaseTypeException>(() => Measure(new object?[] { deepest }));
        Should.Throw<DatabaseTypeException>(() => Measure(most.Append(node).ToArray()));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should count labels, types and properties toward the size bound")]
    public void Measure_EntityBytes_ShouldApplySizeBound()
    {
        // Arrange: list header 5, tag 1, identity 8, two counts 8, key 5, scalar envelope 5,
        // string type, collation and terminator 4.
        const int framing = 36;
        string text = new('a', GraphValueCodec.MaxPayloadLength - framing);
        object?[] List(string value) => [new GraphNode(new(1), [], new Dictionary<string, object?> { ["k"] = value })];

        // Act / Assert
        Measure(List(text)).ShouldBe(GraphValueCodec.MaxPayloadLength);
        Should.Throw<DatabaseTypeException>(() => Measure(List(text + "a")));
        Should.Throw<DatabaseTypeException>(() => Measure(new GraphNode(new(1), [text, text], new Dictionary<string, object?>())));
        Should.Throw<DatabaseTypeException>(() => Measure(new GraphRelationship(new(1), text + new string('a', framing), new(1), new(1), new Dictionary<string, object?>())));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should refuse to write a disconnected path or a container property")]
    public void Measure_InvalidEntity_ShouldRefuse()
    {
        // Arrange
        var connected = Path(2);
        object[] values =
        [
            new GraphPath([], []),
            new GraphPath(connected.Nodes, []),
            new GraphPath([Node(1), Node(3)], connected.Relationships),
            new GraphPath([Node(1)], connected.Relationships),
            new GraphNode(new(1), [], new Dictionary<string, object?> { ["k"] = new object?[] { 1L } }),
            new GraphNode(new(1), [], new Dictionary<string, object?> { ["k"] = new Dictionary<string, object?>() }),
            new GraphNode(new(1), [], new Dictionary<string, object?> { ["k"] = Node(2) }),
            new GraphNode(new(1), ["\ud800"], new Dictionary<string, object?>()),
        ];

        // Act / Assert
        foreach (object value in values) { Should.Throw<DatabaseTypeException>(() => Measure(value)); }
    }

    public static IEnumerable<object[]> Malformed()
    {
        byte[] identity = [1, 0, 0, 0, 0, 0, 0, 0];
        byte[] zero = new byte[8];
        byte[] none = [0, 0, 0, 0];
        byte[] one = [1, 0, 0, 0];
        byte[] negative = [255, 255, 255, 255];
        byte[] huge = [255, 255, 255, 127];
        byte[] key = [.. one, 107];
        yield return [new byte[] { 10 }];
        yield return [(byte[])[10, .. zero, .. none, .. none]];
        yield return [(byte[])[10, .. identity, .. negative, .. none]];
        yield return [(byte[])[10, .. identity, .. huge, .. none]];
        yield return [(byte[])[10, .. identity, .. none, .. negative]];
        yield return [(byte[])[10, .. identity, .. none, .. huge]];
        yield return [(byte[])[10, .. identity, .. one, .. huge, .. none]];
        yield return [(byte[])[10, .. identity, .. one, .. one, 255, .. none]];
        yield return [(byte[])[10, .. identity, .. none, 2, 0, 0, 0, .. key, 3, 1, .. key, 3, 2]];
        yield return [(byte[])[10, .. identity, .. none, .. one, .. key]];
        foreach (byte tag in new byte[] { 1, 2, 10, 11, 12, 13, 255 })
        { yield return [(byte[])[10, .. identity, .. none, .. one, .. key, tag, .. identity, .. none, .. none]]; }
        yield return [(byte[])[11, .. zero, .. identity, .. identity, .. none, .. none]];
        yield return [(byte[])[11, .. identity, .. zero, .. identity, .. none, .. none]];
        yield return [(byte[])[11, .. identity, .. identity, .. zero, .. none, .. none]];
        yield return [(byte[])[11, .. identity, .. identity, .. identity, .. huge, .. none]];
        yield return [(byte[])[12, .. none]];
        yield return [(byte[])[12, .. negative]];
        yield return [(byte[])[12, .. huge]];
        yield return [(byte[])[12, 2, 0, 0, 0, .. identity, .. none, .. none, .. identity, .. none, .. none]];
        yield return [(byte[])[12, 2, 0, 0, 0, .. identity, .. none, .. none, .. identity, .. none, .. none,
            .. identity, .. identity, 2, 0, 0, 0, 0, 0, 0, 0, .. none, .. none]];
        yield return [(byte[])[10, .. identity, .. none, .. none, 0]];
        yield return [new byte[] { 13 }];
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should report a malformed entity as a protocol violation")]
    [MemberData(nameof(Malformed))]
    public void Decode_MalformedEntity_ShouldReject(byte[] payload)
    {
        // Act / Assert
        Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(payload));
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should decode cut and changed bytes or report a protocol violation")]
    public void Decode_DamagedEntity_ShouldOnlyThrowProtocolException()
    {
        // Arrange
        byte[] payload = Encode(new object?[] { new GraphNode(new(1), ["A", "é"], Properties()), Path(3) });

        // Act / Assert
        for (int length = 0; length < payload.Length; length++)
        {
            byte[] cut = payload[..length];
            Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(cut));
        }
        for (int i = 0; i < payload.Length; i++)
        {
            foreach (byte change in new byte[] { 1, 0x80, 0xff })
            {
                byte[] changed = (byte[])payload.Clone();
                changed[i] ^= change;
                try { GraphValueCodec.Decode(changed); }
                catch (ProtocolException) { }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Protocol] - Entity values: Should refuse a claimed count before a large allocation")]
    [InlineData(10)]
    [InlineData(12)]
    public void Decode_ImpossibleEntityCount_ShouldBoundAllocations(int tag)
    {
        // Arrange
        byte[] payload = tag == 10 ? [10, 1, 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 0, 0, 0, 0, 0] : [12, 255, 255, 255, 0, 0, 0, 0, 0];
        try { GraphValueCodec.Decode(payload); } catch (ProtocolException) { }

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        bool refused = false;
        try { GraphValueCodec.Decode(payload); } catch (ProtocolException) { refused = true; }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        refused.ShouldBeTrue();
        allocated.ShouldBeLessThan(16_384);
    }

    // The engine writes entities through this call; the public encoder is the request side.
    private static byte[] Encode(object? value)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        int count = 0;
        GraphValueEncoding.Write<GraphEncodingMessages>(writer, value, 0, ref count, new DatabaseKeyWriter(32), entities: true);
        return stream.ToArray();
    }

    private static int Measure(object? value) => GraphValueEncoding.Measure<GraphEncodingMessages>(value, entities: true);

    private static GraphNode Node(ulong id) => new(new(id), ["N"], new Dictionary<string, object?> { ["k"] = (long)id });

    private static GraphPath Path(int count) => new(
        Enumerable.Range(1, count).Select(id => Node((ulong)id)).ToArray(),
        Enumerable.Range(1, count - 1).Select(id => new GraphRelationship(new((ulong)id), "T",
            new((ulong)(id % 2 == 1 ? id : id + 1)), new((ulong)(id % 2 == 1 ? id + 1 : id)), new Dictionary<string, object?> { ["w"] = id })).ToArray());

    private static Dictionary<string, object?> Properties() => new()
    {
        ["null"] = null, ["true"] = true, ["sbyte"] = (sbyte)-1, ["byte"] = (byte)200, ["short"] = (short)-2, ["ushort"] = (ushort)60_000,
        ["int"] = 3, ["uint"] = 4_000_000_000U, ["long"] = 4L, ["ulong"] = ulong.MaxValue, ["float"] = 0.1f, ["double"] = 0.1d,
        ["decimal"] = 1.20m, ["text"] = "é\0", ["é"] = "", ["vector"] = DatabaseVector.Create([1.5f, -2f]), ["point"] = GraphPoint.Create(4979, 1, 2, 3),
    };

    private static void ShouldMatch(GraphNode actual, GraphNode expected)
    {
        actual.Id.ShouldBe(expected.Id);
        actual.Labels.ShouldBe(expected.Labels);
        ShouldMatch(actual.Properties, expected.Properties);
    }

    private static void ShouldMatch(GraphRelationship actual, GraphRelationship expected)
    {
        (actual.Id, actual.Type, actual.From, actual.To).ShouldBe((expected.Id, expected.Type, expected.From, expected.To));
        ShouldMatch(actual.Properties, expected.Properties);
    }

    private static void ShouldMatch(IReadOnlyDictionary<string, object?> actual, IReadOnlyDictionary<string, object?> expected)
    {
        actual.Keys.ShouldBe(expected.Keys);
        foreach (var (key, value) in expected)
        {
            actual[key].ShouldBe(value);
            actual[key]?.GetType().ShouldBe(value?.GetType());
            if (value is decimal number) { decimal.GetBits((decimal)actual[key]!).ShouldBe(decimal.GetBits(number)); }
        }
    }
}
