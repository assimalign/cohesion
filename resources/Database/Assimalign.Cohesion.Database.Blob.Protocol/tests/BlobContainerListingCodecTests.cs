using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol.Tests;

public sealed class BlobContainerListingCodecTests
{
    private const string schemaPayload = "00000002CEBB010000000364CEB2";

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: Request bytes and message capability are fixed")]
    public async Task ListContainers_EmptyRequest_ShouldPreserveFrameBytes()
    {
        var request = new BlobListContainersMessage();
        var type = (ProtocolMessageType)BlobProtocolMessageType.ListContainers;
        await VerifyFrameAsync(type, request.Encode(), "000000004B");
        BlobListContainersMessage.Decode([]);
        Should.Throw<ProtocolException>(() => BlobListContainersMessage.Decode([0]));
        Should.Throw<ProtocolException>(() => BlobListContainersMessage.Decode("other-database"u8));

        BlobProtocol.Family.Supports(type).ShouldBeTrue();
        BlobProtocol.Family.Supports((ProtocolMessageType)BlobProtocolMessageType.ContainerProperties).ShouldBeTrue();
        var capability = BlobProtocol.Family.Capabilities.ShouldHaveSingleItem();
        capability.Name.ShouldBe("blob.container-list");
        capability.MessageTypes.ShouldBe(new byte[] { 75, 76 });
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: Ownership rows preserve independent frame bytes")]
    [InlineData("é", "Adhoc", null, "000000074C00000002C3A900")]
    [InlineData("λ", "Schema", "dβ", "0000000E4C" + schemaPayload)]
    public async Task ContainerProperties_IndependentVectors_ShouldPreserveEachField(string name, string owner, string? owningSchema, string hex)
    {
        var row = new BlobContainerProperties { Name = name, Owner = owner, OwningSchema = owningSchema };
        await VerifyFrameAsync((ProtocolMessageType)BlobProtocolMessageType.ContainerProperties,
            new BlobContainerPropertiesMessage(row).Encode(), hex);

        var decoded = BlobContainerPropertiesMessage.Decode(Convert.FromHexString(hex).AsSpan(5)).Properties;
        decoded.Name.ShouldBe(name);
        decoded.Owner.ShouldBe(owner);
        decoded.OwningSchema.ShouldBe(owningSchema);
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: The existing completion carries the row count")]
    public async Task OperationComplete_ReusedForContainers_ShouldPreserveFrameBytes()
    {
        await VerifyFrameAsync((ProtocolMessageType)BlobProtocolMessageType.OperationComplete,
            new BlobOperationCompleteMessage(2).Encode(), "000000084A0000000000000002");
        BlobOperationCompleteMessage.Decode(Convert.FromHexString("0000000000000002")).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: Truncated rows and trailing bytes are refused")]
    public void ContainerProperties_TruncatedOrTrailingPayload_ShouldReject()
    {
        foreach (string hex in new[] { schemaPayload, "00000002C3A900" })
        {
            byte[] payload = Convert.FromHexString(hex);
            for (int size = 0; size < payload.Length; size++)
            {
                int prefixLength = size;
                Should.Throw<ProtocolException>(() => BlobContainerPropertiesMessage.Decode(payload.AsSpan(0, prefixLength)));
            }
            byte[] trailing = [.. payload, 0];
            Should.Throw<ProtocolException>(() => BlobContainerPropertiesMessage.Decode(trailing));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: Invalid UTF-8, lengths and ownership are refused")]
    [InlineData("FFFFFFFF00")]
    [InlineData("0000000000")]
    [InlineData("00000002C08000")]
    [InlineData("00000002616202")]
    [InlineData("00000002616201FFFFFFFF")]
    [InlineData("0000000261620100000000")]
    [InlineData("000000026162010000000120")]
    [InlineData("0000000261620100000002C080")]
    [InlineData("000000026162000000000173")]
    public void ContainerProperties_MalformedPayload_ShouldReject(string hex)
    {
        byte[] payload = Convert.FromHexString(hex);
        Should.Throw<ProtocolException>(() => BlobContainerPropertiesMessage.Decode(payload));
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: String byte limits apply on both codec paths")]
    public void ContainerProperties_OverlongStrings_ShouldRejectEvenWhenAllBytesArePresent()
    {
        const int overlong = 65_536;
        var namePayload = new byte[sizeof(int) + overlong + sizeof(byte)];
        BinaryPrimitives.WriteInt32BigEndian(namePayload, overlong);
        namePayload.AsSpan(sizeof(int), overlong).Fill((byte)'a');
        byte[] schemaPrefix = Convert.FromHexString("00000001610100010000");
        byte[] schemaBytes = new byte[overlong];
        schemaBytes.AsSpan().Fill((byte)'b');
        byte[] schemaTooLong = [.. schemaPrefix, .. schemaBytes];

        Should.Throw<ProtocolException>(() => BlobContainerPropertiesMessage.Decode(namePayload));
        Should.Throw<ProtocolException>(() => BlobContainerPropertiesMessage.Decode(schemaTooLong));
        string tooLong = new('λ', overlong / 2);
        Should.Throw<ProtocolException>(() => new BlobContainerPropertiesMessage(new() { Name = tooLong, Owner = "Adhoc" }).Encode());
        Should.Throw<ProtocolException>(() => new BlobContainerPropertiesMessage(new() { Name = "a", Owner = "Schema", OwningSchema = tooLong }).Encode());
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container listing: The encoder refuses invalid Unicode and owner combinations")]
    public void ContainerProperties_InvalidValues_ShouldReject()
    {
        BlobContainerProperties[] invalid =
        [
            new() { Name = "", Owner = "Adhoc" },
            new() { Name = "\ud800", Owner = "Adhoc" },
            new() { Name = "a", Owner = "adhoc" },
            new() { Name = "a", Owner = "Adhoc", OwningSchema = "db" },
            new() { Name = "a", Owner = "Schema" },
            new() { Name = "a", Owner = "Schema", OwningSchema = " " },
            new() { Name = "a", Owner = "Schema", OwningSchema = "\ud800" },
        ];
        foreach (var row in invalid)
        {
            Should.Throw<ProtocolException>(() => new BlobContainerPropertiesMessage(row).Encode());
        }
        Should.Throw<ProtocolException>(() => default(BlobContainerPropertiesMessage).Encode());
    }

    private static async Task VerifyFrameAsync(ProtocolMessageType type, byte[] payload, string expectedHex)
    {
        using var stream = new MemoryStream();
        await using var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true);
        await writer.WriteFrameAsync(new(type, payload), CancellationToken.None);
        stream.ToArray().ShouldBe(Convert.FromHexString(expectedHex));
    }
}
