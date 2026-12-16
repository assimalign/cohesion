using System;
using System.Collections.Generic;
using Assimalign.Cohesion.Database.Protocol;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Protocol.Tests;

public class ProtocolMessageTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Protocol] - Spatial columns cannot appear on SQL result headers")]
    [InlineData(22)]
    [InlineData(23)]
    public void ResultHeader_SpatialColumn_ShouldRefuseBothDirections(byte tag)
    {
        Should.Throw<ProtocolException>(() => new ProtocolResultHeaderMessage([("v", tag, null, null)]).Encode());
        var bytes = new ProtocolResultHeaderMessage([("v", 4, null, null)]).Encode();
        bytes[^5] = tag;
        Should.Throw<ProtocolException>(() => ProtocolResultHeaderMessage.Decode(bytes));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Protocol] - Only an array column has the required extra element byte")]
    public void ResultHeader_Array_ShouldPinElementByte()
    {
        var message = new ProtocolResultHeaderMessage([("a", 21, 4, 19), ("b", 4, null, null)]);
        byte[] bytes = [255,255,255,254, 0,0,0,2, 0,0,0,1,97,21, 0,0,0,4,19, 0,0,0,1,98,4, 255,255,255,255];
        message.Encode().ShouldBe(bytes);
        ProtocolResultHeaderMessage.Decode(bytes).Columns[0].ElementType.ShouldBe((byte)19);
        foreach (byte invalid in new byte[] { 0, 20, 21, 22, 23, 255 })
        {
            bytes[18] = invalid;
            Should.Throw<ProtocolException>(() => ProtocolResultHeaderMessage.Decode(bytes));
        }
        Should.Throw<ProtocolException>(() => new ProtocolResultHeaderMessage([("x",21,null,null)]).Encode());
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Protocol: model payloads carry versioned column metadata")]
    public void Messages_EncodeDecode_ShouldRoundTrip()
    {
        ((byte)SqlProtocolMessageType.Execute).ShouldBe((byte)5);
        ((byte)SqlProtocolMessageType.ResultHeader).ShouldBe((byte)6);
        ((byte)SqlProtocolMessageType.ResultRow).ShouldBe((byte)7);
        ((byte)SqlProtocolMessageType.ResultComplete).ShouldBe((byte)8);
        ((byte)SqlProtocolMessageType.Transaction).ShouldBe((byte)9);

        var execute = new ProtocolExecuteMessage("SELECT * FROM users WHERE id = @id;", new Dictionary<string, byte[]>
        {
            ["id"] = new byte[] { 0x05, 0x01, 0x02 },
        });
        var decodedExecute = ProtocolExecuteMessage.Decode(execute.Encode());
        decodedExecute.Statement.ShouldBe(execute.Statement);
        decodedExecute.Parameters["id"].ShouldBe(new byte[] { 0x05, 0x01, 0x02 });

        var headerMessage = new ProtocolResultHeaderMessage(new List<(string, byte, int?, byte?)> { ("id", 5, null, null), ("name", 19, 3, null) });
        var decodedHeader = ProtocolResultHeaderMessage.Decode(headerMessage.Encode());
        decodedHeader.Columns.Count.ShouldBe(2);
        decodedHeader.Columns[1].Name.ShouldBe("name");
        decodedHeader.Columns[1].Type.ShouldBe((byte)19);
        decodedHeader.Columns[1].MaxLength.ShouldBe(3);

        var complete = new ProtocolResultCompleteMessage(42);
        ProtocolResultCompleteMessage.Decode(complete.Encode()).AffectedCount.ShouldBe(42);
        ProtocolExecuteMessage.Create("X").Encode().ShouldBe(new byte[] { 0, 0, 0, 1, 88, 0, 0, 0, 0 });
        new ProtocolResultHeaderMessage(new[] { ("id", (byte)5, (int?)null, (byte?)null) }).Encode()
            .ShouldBe(new byte[] { 255, 255, 255, 254, 0, 0, 0, 1, 0, 0, 0, 2, 105, 100, 5, 255, 255, 255, 255 });
        new ProtocolResultCompleteMessage(42).Encode().ShouldBe(new byte[] { 0, 0, 0, 0, 0, 0, 0, 42 });
        Should.Throw<ProtocolException>(() => ProtocolExecuteMessage.Decode(new byte[] { 0, 0, 0, 5, 65 }));
        Should.Throw<ProtocolException>(() => ProtocolResultCompleteMessage.Decode(new byte[] { 1, 2 }));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Protocol: old and malformed result headers are refused")]
    public void Decode_UnsupportedOrMalformedHeader_ShouldThrowProtocolException()
    {
        // Arrange
        byte[] valid = new ProtocolResultHeaderMessage(new[] { ("c", (byte)19, (int?)3, (byte?)null) }).Encode();
        byte[] invalidLength = (byte[])valid.Clone();
        invalidLength[^1] = 0;
        // Act / Assert
        Should.Throw<ProtocolException>(() => ProtocolResultHeaderMessage.Decode(new byte[] { 0, 0, 0, 0 }));
        Should.Throw<ProtocolException>(() => ProtocolResultHeaderMessage.Decode(valid.AsSpan(0, valid.Length - 1)));
        Should.Throw<ProtocolException>(() => ProtocolResultHeaderMessage.Decode(invalidLength));
        Should.Throw<ProtocolException>(() => ProtocolResultHeaderMessage.Decode([.. valid, 0]));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Protocol: a parameter length that overflows the bounds check is rejected")]
    public void Decode_ParameterLengthOverflowingTheBoundsCheck_ShouldThrowProtocolException()
    {
        // Arrange: empty statement, one parameter, empty name, length = int.MaxValue.
        // The old guard computed position + length, which wraps negative and passes.
        byte[] payload =
        [
            0x00, 0x00, 0x00, 0x00, // statement: zero-length string
            0x00, 0x00, 0x00, 0x01, // parameter count: 1
            0x00, 0x00, 0x00, 0x00, // parameter name: zero-length string
            0x7F, 0xFF, 0xFF, 0xFF, // parameter length: int.MaxValue
        ];

        // Act / Assert
        Should.Throw<ProtocolException>(() => ProtocolExecuteMessage.Decode(payload));
    }
}