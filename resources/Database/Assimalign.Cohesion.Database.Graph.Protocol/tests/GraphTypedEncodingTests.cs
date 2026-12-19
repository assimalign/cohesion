using System;
using System.Buffers.Binary;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Protocol.Tests;

public sealed class GraphTypedEncodingTests
{
    [Fact(DisplayName = "Cohesion Test [Graph.Protocol] - Typed tags measure exactly and reject malformed lengths, dimensions and reference systems")]
    public void Decode_TypedValues_ShouldValidateBeforeReturning()
    {
        var vector = DatabaseVector.Create([1,-2,3.5f]);
        var point = GraphPoint.Create(4979, 1, 2, 3);
        byte[] encoded = GraphValueCodec.Encode(vector);
        encoded[0].ShouldBe((byte)8);
        encoded[5..].ShouldBe(DatabaseValueCodec.EncodeComponent(vector));
        GraphValueCodec.Decode(encoded).ShouldBe(vector);
        byte[] coordinates = GraphValueCodec.Encode(point);
        coordinates[0].ShouldBe((byte)9);
        coordinates.Length.ShouldBe(30);
        GraphValueCodec.Decode(coordinates).ShouldBe(point);

        foreach (byte[] payload in new[] { encoded, coordinates })
        {
            for (int i = 0; i < payload.Length; i++)
            { Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(payload.AsSpan(0, i))); }
        }
        BinaryPrimitives.WriteInt32LittleEndian(encoded.AsSpan(1), int.MaxValue);
        Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(encoded));
        BinaryPrimitives.WriteInt32LittleEndian(coordinates.AsSpan(1), 42);
        Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(coordinates));
        Should.Throw<ArgumentException>(() => GraphPoint.Create(42,1,2)).Data[nameof(Diagnostic.Code)].ShouldBe("CG03003");
        coordinates = GraphValueCodec.Encode(point);
        coordinates[5] = 2;
        Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(coordinates[..22]));
        coordinates = GraphValueCodec.Encode(point);
        BinaryPrimitives.WriteDoubleLittleEndian(coordinates.AsSpan(22), double.NaN);
        Should.Throw<ProtocolException>(() => GraphValueCodec.Decode(coordinates));
    }
}
