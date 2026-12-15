using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Catalog.Tests;

public sealed class GraphCatalogTypeTests
{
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

    [Theory(DisplayName = "Cohesion Test [Graph.Catalog] - Graph types: every new kind round-trips only at v6")]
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
        bytes[17].ShouldBe((byte)6);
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
