using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Covers the reader of a stored node, relationship and index registration.
/// </summary>
public sealed class GraphRecordCodecTests
{
    /// <summary>
    /// A record comes back with every value, its type included.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Record codec: a node, a relationship and a registration come back whole")]
    public void Decode_EveryScalar_ShouldGiveTheEncodedRecord()
    {
        // Arrange
        var node = Node();
        var relationship = Relationship();
        var registration = new GraphRecord(3, 2, Label: "Pérson", PropertyKey: "näme", Revision: 1);

        // Act
        var readNode = GraphRecordCodec.Decode(Encode(node));
        var readRelationship = GraphRecordCodec.Decode(Encode(relationship));
        var readRegistration = GraphRecordCodec.Decode(Encode(registration));

        // Assert
        readNode.Kind.ShouldBe((byte)1);
        readNode.Id.ShouldBe(7UL);
        readNode.Revision.ShouldBe(9UL);
        readNode.LabelIds.ShouldBe(node.LabelIds);
        readNode.Node!.Value.Labels.ShouldBe(node.Node!.Value.Labels);
        Same(readNode.Node.Value.Properties, node.Node.Value.Properties);
        readRelationship.Kind.ShouldBe((byte)2);
        readRelationship.TypeId.ShouldBe(relationship.TypeId);
        readRelationship.Revision.ShouldBe(3UL);
        var edge = readRelationship.Relationship!.Value;
        (edge.Id, edge.SourceId, edge.TargetId, edge.Type).ShouldBe((8UL, 1UL, 2UL, "KNOWS"));
        Same(edge.Properties, relationship.Relationship!.Value.Properties);
        readRegistration.ShouldBe(registration);
    }

    /// <summary>
    /// A record without labels and properties comes back empty.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Record codec: a node without labels and properties comes back empty")]
    public void Decode_EmptyNode_ShouldGiveNoLabelsAndProperties()
    {
        // Arrange
        byte[] bytes = Encode(new GraphRecord(1, 4, new StoredGraphNode(4, [], new Dictionary<string, object?>()), LabelIds: []));

        // Act
        var record = GraphRecordCodec.Decode(bytes);

        // Assert
        record.Node!.Value.Labels.ShouldBeEmpty();
        record.Node.Value.Properties.ShouldBeEmpty();
        record.LabelIds.ShouldBeEmpty();
    }

    /// <summary>
    /// A record that ends early is corrupt wherever it ends.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Record codec: a record cut at any byte is corrupt")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Decode_CutRecord_ShouldThrowStorageCorruption(int kind)
    {
        // Arrange
        byte[] bytes = Encode(kind switch { 1 => Node(), 2 => Relationship(), _ => new GraphRecord(3, 2, Label: "Person", PropertyKey: "name") });

        for (int length = 0; length < bytes.Length; length++)
        {
            // Act
            var error = Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes.AsMemory(0, length), new PageId(3), 5), $"length {length}");

            // Assert
            error.PageId.ShouldBe(new PageId(3));
        }
        Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes.Append((byte)0).ToArray()));
    }

    /// <summary>
    /// A changed byte gives another record or a corrupt one, and no other failure.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Record codec: a changed byte never fails in another way than as a corrupt record")]
    [InlineData(1)]
    [InlineData(2)]
    public void Decode_ChangedByte_ShouldReadOrThrowStorageCorruption(int kind)
    {
        // Arrange
        byte[] bytes = Encode(kind == 1 ? Node() : Relationship());
        int corrupt = 0;

        // Act
        for (int position = 16; position < bytes.Length; position++)
        {
            byte before = bytes[position];
            for (int value = 0; value < 256; value++)
            {
                bytes[position] = (byte)value;
                try { GraphRecordCodec.Decode(bytes); }
                catch (StorageCorruptionException) { corrupt++; }
            }
            bytes[position] = before;
        }

        // Assert
        corrupt.ShouldBeGreaterThan(1000);
    }

    /// <summary>
    /// A string length, a decimal and a text that no writer stores make the record corrupt.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Graph] - Record codec: a value that no writer stores is corrupt")]
    [InlineData("02 FF FF FF FF 0F", "a length of -1")]
    [InlineData("02 80 80 80 80 80 01", "a length of six bytes")]
    [InlineData("02 05 61", "a length past the end")]
    [InlineData("02 01 FF", "a byte that is no UTF-8")]
    [InlineData("02 02 E2 82", "a character that is cut")]
    [InlineData("0B 01 00 00 00 00 00 00 00 00 00 00 00 00 00 FF 00", "a decimal with a scale of 255")]
    [InlineData("0C 00 00 00 00 00 00 F0 7F", "an infinite double")]
    [InlineData("0E 09 00 00 00 01 02 03", "a vector past the end")]
    [InlineData("11", "a tag that is not known")]
    public void Decode_InvalidValue_ShouldThrowStorageCorruption(string value, string reason)
    {
        // Arrange: a node with one property k, whose value is replaced.
        byte[] valid = Encode(new GraphRecord(1, 4, new StoredGraphNode(4, [], new Dictionary<string, object?> { ["k"] = null }), LabelIds: []));
        byte[] bytes = [.. valid[..^1], .. Convert.FromHexString(value.Replace(" ", ""))];

        // Act
        var error = Should.Throw<StorageCorruptionException>(() => GraphRecordCodec.Decode(bytes), reason);

        // Assert
        error.Message.ShouldNotBeEmpty();
        GraphRecordCodec.Decode(valid).Node!.Value.Properties["k"].ShouldBeNull();
    }

    /// <summary>
    /// The labels and property names of two records are one string each, and a property's text is not shared.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Record codec: two records share the strings of their labels and property names")]
    public void Decode_TwoRecords_ShouldShareNames()
    {
        // Arrange
        byte[] bytes = Encode(Node());
        byte[] edge = Encode(Relationship());
        var names = new GraphRecordNames();

        // Act
        var first = GraphRecordCodec.Decode(bytes, names: names).Node!.Value;
        var second = GraphRecordCodec.Decode(bytes, names: names).Node!.Value;
        var relationship = GraphRecordCodec.Decode(edge, names: names).Relationship!.Value;

        // Assert
        second.Labels.ShouldBe(first.Labels);
        second.Labels[0].ShouldBeSameAs(first.Labels[0]);
        relationship.Type.ShouldBeSameAs(GraphRecordCodec.Decode(edge, names: names).Relationship!.Value.Type);
        second.Properties.Keys.Single(key => key == "text").ShouldBeSameAs(first.Properties.Keys.Single(key => key == "text"));
        second.Properties["text"].ShouldNotBeSameAs(first.Properties["text"]);
    }

    /// <summary>
    /// More names than the store shares are each read as they are.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Graph] - Record codec: names that replace each other are read as they are")]
    public void Read_ManyNames_ShouldGiveEachName()
    {
        // Arrange
        var names = new GraphRecordNames();
        string[] expected = Enumerable.Range(0, 5000).Select(value => (value % 3 == 0 ? "name" : value % 3 == 1 ? "é" : "") + value).ToArray();

        // Act
        string[] actual = [.. expected.Concat(expected).Select(name => names.Read(Encoding.UTF8.GetBytes(name)))];

        // Assert
        actual.ShouldBe([.. expected, .. expected]);
        names.Read([]).ShouldBe("");
    }

    private static byte[] Encode(GraphRecord record) => GraphRecordCodec.Encode(record, new TransactionSequence(1));

    private static GraphRecord Node() => new(1, 7, new StoredGraphNode(7, ["Person", "Pérson", new string('L', 80)], Scalars()),
        Revision: 9, LabelIds: [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()]);

    private static GraphRecord Relationship() => new(2, 8, Relationship: new StoredGraphRelationship(8, 1, 2, "KNOWS", Scalars()),
        Revision: 3, TypeId: Guid.NewGuid());

    private static Dictionary<string, object?> Scalars() => new()
    {
        ["none"] = null, ["true"] = true, ["false"] = false, ["text"] = "a text", ["empty"] = "", ["wide"] = "日本語 😀 " + new string('x', 200),
        ["sbyte"] = (sbyte)-5, ["byte"] = (byte)200, ["short"] = (short)-300, ["ushort"] = (ushort)60000, ["int"] = -70000, ["uint"] = 4000000000u,
        ["long"] = long.MinValue, ["ulong"] = ulong.MaxValue, ["decimal"] = -12345678901234567890.123456789m, ["double"] = -1.5e300, ["float"] = 0.25f,
        ["vector"] = DatabaseVector.Create([1f, -2f, 3.5f]), ["point"] = GraphPoint.Create(7203, 1.5, -2.5), ["point3"] = GraphPoint.Create(9157, 1, 2, 3),
        ["schlüssel"] = 1L, [new string('k', 90)] = 2L,
    };

    private static void Same(IReadOnlyDictionary<string, object?> actual, IReadOnlyDictionary<string, object?> expected)
    {
        actual.Keys.Order(StringComparer.Ordinal).ShouldBe(expected.Keys.Order(StringComparer.Ordinal));
        foreach (var pair in expected)
        {
            actual[pair.Key].ShouldBe(pair.Value, pair.Key);
            actual[pair.Key]?.GetType().ShouldBe(pair.Value!.GetType(), pair.Key);
        }
    }
}
