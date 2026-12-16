using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlArrayWireTests
{
    private static void Decode(byte[] bytes)
        => SqlDatabaseServerSession.DecodeParameter("p", bytes);

    [Theory(DisplayName = "Cohesion Test [Sql] - Malformed array cells are protocol failures")]
    [InlineData("150000000000")]
    [InlineData("151400000000")]
    [InlineData("151500000000")]
    [InlineData("15FF00000000")]
    [InlineData("150400010000")]
    [InlineData("15040000FFFF")]
    [InlineData("15040000FFFF00")]
    [InlineData("1504FFFFFFFF")]
    [InlineData("15040000000900")]
    [InlineData("15040000000100800000")]
    [InlineData("15040000000000")]
    [InlineData("15040000000180")]
    public async Task Decode_InvalidCell_ShouldFailWithProtocolError(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        var local = Should.Throw<ProtocolException>(() => Decode(bytes));
        local.Message.ShouldBe("Invalid SQL array cell for parameter 'p'.");
        await using var harness = await ServerTestHarness.StartAsync();
        await using var client = await harness.DialAsync();
        await client.HandshakeAsync();

        var request = new ProtocolExecuteMessage("SELECT @p", new Dictionary<string, byte[]> { ["p"] = bytes });
        await client.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, request.Encode());
        var frame = await client.ExpectAsync(ProtocolMessageType.Error);

        client.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK02008");
        var error = ProtocolErrorMessage.Decode(frame.Payload.Span);
        error.Code.ShouldBe(ProtocolErrorCode.ProtocolViolation);
        error.Message.ShouldBe(local.Message);
        (await client.ReadAsync()).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Array truncation and deterministic bit flips cannot escape the protocol boundary")]
    public void Decode_DamagedCells_ShouldFailSafely()
    {
        var bytes = DatabaseValueCodec.EncodeComponent(new int?[] { 1, null, 3, -1, 5, 0, 6, 7, null });
        for (int i = 0; i < bytes.Length; i++)
        {
            Should.Throw<ProtocolException>(() => Decode(bytes[..i]));
            for (int bit = 1; bit <= 128; bit <<= 1)
            {
                bytes[i] ^= (byte)bit;
                try { Decode(bytes); }
                catch (ProtocolException) { }
                bytes[i] ^= (byte)bit;
            }
        }
    }
}
