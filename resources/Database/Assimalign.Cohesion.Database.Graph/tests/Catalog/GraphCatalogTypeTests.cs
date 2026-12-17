using System;
using System.IO;
using System.Linq;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Catalog.Tests;

public sealed class GraphCatalogTypeTests
{
    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - Reject malformed vector index fields")]
    [InlineData(6)] [InlineData(5)] [InlineData(1)]
    public void Decode_InvalidVectorField_ShouldRefuseCorruption(int fromEnd)
    {
        var index = new GraphIndexMetadata("ix", GraphIndexKind.Vector, GraphIndexElementKind.Relationship,
            [Guid.NewGuid()], ["v"], null, 64, GraphVectorSimilarity.Cosine);
        var bytes = GraphCatalogCodec.Encode(new CatalogRecord(index: index), new TransactionSequence(1));
        GraphCatalogCodec.Decode(bytes).Index.ShouldBe(index);
        bytes[^fromEnd] = fromEnd == 5 ? (byte)0 : byte.MaxValue;
        var error = Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(bytes));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - SQL arrays cannot be stored in property or constraint records")]
    [InlineData(false)]
    [InlineData(true)]
    public void Codec_ArrayRecord_ShouldRefuseBothDirections(bool constraint)
    {
        var id = Guid.NewGuid();
        CatalogRecord Record(DatabaseType type) => constraint
            ? new(constraint: new(id, "typed", "p", type))
            : new(property: new(id, "p", type, true));
        var writer = new TransactionSequence(7);
        Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Encode(Record(DatabaseType.Array), writer))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
        byte[] data = GraphCatalogCodec.Encode(Record(DatabaseType.Int32), writer);
        data[constraint ? ^1 : ^2] = (byte)DatabaseType.Array;
        Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(data))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - Malformed index records report catalog corruption")]
    [InlineData("method")]
    [InlineData("element")]
    [InlineData("analyzer")]
    [InlineData("null analyzer")]
    [InlineData("null first key")]
    [InlineData("empty first key")]
    [InlineData("null key")]
    [InlineData("empty key")]
    [InlineData("repeated owner")]
    [InlineData("empty owner")]
    [InlineData("repeated key")]
    [InlineData("negative owners")]
    [InlineData("excess owners")]
    [InlineData("negative keys")]
    [InlineData("excess keys")]
    [InlineData("128 properties")]
    public void Codec_DamagedIndex_ShouldReportCorruption(string damage)
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var expected = new GraphIndexMetadata("ix", GraphIndexKind.FullText, GraphIndexElementKind.Node,
            [first, second], ["p", "q"], "simple");
        byte[] valid = Image("");
        valid.ShouldBe(GraphCatalogCodec.Encode(new CatalogRecord(index: expected), new TransactionSequence(7)));
        GraphCatalogCodec.Decode(valid).Index.ShouldBe(expected);

        byte[] damaged = Image(damage);
        var error = Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(damaged));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");

        byte[] Image(string fault)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(7UL);
            writer.Write(0UL);
            writer.Write((byte)4);
            writer.Write(GraphCatalogCodec.FormatVersion);
            writer.Write(first.ToByteArray());
            Text("ix");
            Text(fault switch { "null first key" => null, "empty first key" => "", _ => "p" });
            writer.Write(fault == "method" ? byte.MaxValue : (byte)GraphIndexKind.FullText);
            if (fault == "method") { return stream.ToArray(); }
            writer.Write(fault == "element" ? byte.MaxValue : (byte)GraphIndexElementKind.Node);
            Text(fault switch { "analyzer" => "unknown", "null analyzer" => null, _ => "simple" });
            writer.Write(fault switch { "negative owners" => -1, "excess owners" => int.MaxValue, _ => 1 });
            writer.Write((fault switch { "repeated owner" => first, "empty owner" => Guid.Empty, _ => second }).ToByteArray());
            writer.Write(fault switch
            {
                "negative keys" => -1, "excess keys" => int.MaxValue, "128 properties" => 127, _ => 1,
            });
            Text(fault switch { "null key" => null, "empty key" => "", "repeated key" => "p", _ => "q" });
            if (fault == "128 properties")
            {
                for (int i = 2; i < 128; i++) { Text("k" + i); }
            }
            return stream.ToArray();

            void Text(string? value)
            {
                if (value is null) { writer.Write(-1); return; }
                var bytes = Encoding.UTF8.GetBytes(value);
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - Graph types: every new kind round-trips only at v9")]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Codec_GraphTypeKind_ShouldRoundTripAndRefuseEarlierCatalogs(byte kind)
    {
        // Arrange
        var property = GraphPropertyTypeDeclaration.Create("p", DatabaseType.Int64, true);
        CatalogRecord record = kind switch
        {
            6 => new(graphType: GraphTypeDeclaration.Create()),
            7 => new(nodeType: GraphNodeTypeDeclaration.Create("N", ["I"], [property])),
            _ => new(edgeType: GraphEdgeTypeDeclaration.Create("T", "N", "M", [property])),
        };

        // Act
        byte[] bytes = GraphCatalogCodec.Encode(record, new TransactionSequence(7));
        var decoded = GraphCatalogCodec.Decode(bytes);

        // Assert
        bytes[17].ShouldBe((byte)9);
        decoded.Kind.ShouldBe(kind);
        decoded.Id.ShouldBe(GraphCatalog.GraphTypeId);
        decoded.Name.ShouldBe(record.Name);
        if (kind == 6) { decoded.GraphType.ShouldNotBeNull().NodeTypes.ShouldBeEmpty(); }
        else if (kind == 7)
        {
            decoded.NodeType!.ImpliedLabels.ShouldBe(["I"]);
            decoded.NodeType.Properties.Select(item => (item.Name, item.Type, item.Required)).ShouldBe([("p", DatabaseType.Int64, true)]);
        }
        else
        {
            (decoded.EdgeType!.SourceNodeType, decoded.EdgeType.TargetNodeType).ShouldBe(("N", "M"));
            decoded.EdgeType.Properties.ShouldHaveSingleItem().Required.ShouldBeTrue();
        }
        foreach (byte version in new byte[] { 3, 4, 5 })
        {
            bytes[17] = version;
            Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(bytes)).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - Mode: only an empty payload or one CLOSED byte identifies CURRENT")]
    [InlineData("")]
    [InlineData("01")]
    [InlineData("00")]
    [InlineData("02")]
    [InlineData("0100")]
    public void Decode_CurrentModePayload_ShouldAcceptOnlyCanonicalModes(string hex)
    {
        // Arrange
        byte[] marker = GraphCatalogCodec.Encode(new CatalogRecord(graphType: GraphTypeDeclaration.Create()), new TransactionSequence(7));
        byte[] bytes = [.. marker, .. Convert.FromHexString(hex)];

        // Act / Assert
        if (hex is "" or "01")
        {
            var record = GraphCatalogCodec.Decode(bytes);
            record.GraphType!.IsClosed.ShouldBe(hex == "01");
            GraphCatalogCodec.Encode(record, new TransactionSequence(7)).ShouldBe(bytes);
        }
        else
        {
            Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(bytes)).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - Graph types: malformed counts flags types identity and trailing bytes are corruption")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Decode_MalformedGraphType_ShouldRefuse(int damage)
    {
        // Arrange
        byte[] bytes = GraphCatalogCodec.Encode(new CatalogRecord(nodeType: GraphNodeTypeDeclaration.Create("N", ["I"],
            [GraphPropertyTypeDeclaration.Create("p", DatabaseType.Int64, true)])), new TransactionSequence(7));
        if (damage == 0) { bytes = bytes[..^1]; }
        else if (damage == 1) { bytes[^1] = 2; }
        else if (damage == 2) { bytes[^2] = 254; }
        else if (damage == 3) { bytes[18] ^= 1; }
        else if (damage == 4) { bytes[39] = 255; bytes[40] = 255; bytes[41] = 255; bytes[42] = 127; }
        else { bytes = [.. bytes, 0]; }

        // Act / Assert
        Should.Throw<GraphCatalogException>(() => GraphCatalogCodec.Decode(bytes)).Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06006");
    }
}
