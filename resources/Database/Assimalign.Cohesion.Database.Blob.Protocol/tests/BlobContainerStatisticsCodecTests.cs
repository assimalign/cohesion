using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Blob.Protocol.Tests;

public sealed class BlobContainerStatisticsCodecTests
{
    private const string emptyPayload = "00000000000000000000000000000000";
    private const string nonemptyPayload = "0000000100000002000000020000000300000000075BCD15";

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container statistics: Request bytes and capability are fixed")]
    public async Task GetContainerStatistics_IndependentVector_ShouldPreserveContainerName()
    {
        const string hex = "000000064D00000002CEBB";
        var request = new BlobGetContainerStatisticsMessage("λ");

        await VerifyFrameAsync(BlobProtocolMessageType.GetContainerStatistics, request.Encode(), hex);
        BlobGetContainerStatisticsMessage.Decode(Convert.FromHexString(hex).AsSpan(5)).Container.ShouldBe("λ");
        BlobProtocol.Family.Supports((ProtocolMessageType)BlobProtocolMessageType.GetContainerStatistics).ShouldBeTrue();
        BlobProtocol.Family.Supports((ProtocolMessageType)BlobProtocolMessageType.ContainerStatistics).ShouldBeTrue();
        BlobProtocol.Family.Capabilities.Single(capability => capability.Name == "blob.container-statistics")
            .MessageTypes.ShouldBe(new byte[] { 77, 78 });
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Protocol] - Container statistics: Responses use signed 64-bit fields and UTC timestamps")]
    [InlineData(0L, 0L, null, "000000104E" + emptyPayload)]
    [InlineData(4_294_967_298L, 8_589_934_595L, 123_456_789L, "000000184E" + nonemptyPayload)]
    [InlineData(1L, 0L, 0L, "000000184E000000000000000100000000000000000000000000000000")]
    public async Task ContainerStatistics_IndependentVectors_ShouldPreserveEachField(long count, long bytes, long? ticks, string hex)
    {
        DateTimeOffset? utc = ticks is { } value ? new DateTimeOffset(value, TimeSpan.Zero) : null;
        var statistics = new BlobContainerStatistics { BlobCount = count, TotalBytes = bytes, LastModified = utc?.ToOffset(TimeSpan.FromHours(1)) };

        await VerifyFrameAsync(BlobProtocolMessageType.ContainerStatistics, new BlobContainerStatisticsMessage(statistics).Encode(), hex);
        var decoded = BlobContainerStatisticsMessage.Decode(Convert.FromHexString(hex).AsSpan(5)).Statistics;
        (decoded.BlobCount, decoded.TotalBytes, decoded.LastModified).ShouldBe((count, bytes, utc));
        (decoded.LastModified?.Offset).ShouldBe(utc?.Offset);
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Protocol] - Container statistics: The request refuses malformed names and trailing bytes")]
    [InlineData("")]
    [InlineData("00000000")]
    [InlineData("000000016100")]
    [InlineData("00000002C080")]
    [InlineData("0000000261")]
    [InlineData("00010000")]
    public void GetContainerStatistics_MalformedPayload_ShouldRefuse(string hex)
    {
        Should.Throw<ProtocolException>(() => BlobGetContainerStatisticsMessage.Decode(Convert.FromHexString(hex)));
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Protocol] - Container statistics: The response refuses inconsistent totals and timestamps")]
    [InlineData("FFFFFFFFFFFFFFFF0000000000000000")]
    [InlineData("00000000000000010000000000000000")]
    [InlineData("0000000000000001FFFFFFFFFFFFFFFF0000000000000000")]
    [InlineData("00000000000000010000000000000000FFFFFFFFFFFFFFFF")]
    [InlineData("000000000000000100000000000000007FFFFFFFFFFFFFFF")]
    [InlineData("00000000000000000000000000000001")]
    [InlineData(emptyPayload + "00")]
    [InlineData(nonemptyPayload + "00")]
    public void ContainerStatistics_MalformedPayload_ShouldRefuse(string hex)
    {
        Should.Throw<ProtocolException>(() => BlobContainerStatisticsMessage.Decode(Convert.FromHexString(hex)));
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container statistics: Truncation is refused at every byte boundary")]
    public void ContainerStatistics_TruncatedPayload_ShouldRefuse()
    {
        byte[] payload = Convert.FromHexString(nonemptyPayload);
        for (int size = 0; size < payload.Length; size++)
        {
            Should.Throw<ProtocolException>(() => BlobContainerStatisticsMessage.Decode(payload.AsSpan(0, size)));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Blob.Protocol] - Container statistics: Encoders refuse invalid names and statistics")]
    public void Encode_InvalidValues_ShouldRefuse()
    {
        Should.Throw<ProtocolException>(() => default(BlobGetContainerStatisticsMessage).Encode());
        Should.Throw<ProtocolException>(() => new BlobGetContainerStatisticsMessage("\ud800").Encode());
        Should.Throw<ProtocolException>(() => new BlobGetContainerStatisticsMessage(new string('λ', 32_768)).Encode());
        Should.Throw<ProtocolException>(() => default(BlobContainerStatisticsMessage).Encode());
        Should.Throw<ProtocolException>(() => new BlobContainerStatisticsMessage(new() { BlobCount = -1 }).Encode());
        Should.Throw<ProtocolException>(() => new BlobContainerStatisticsMessage(new() { TotalBytes = 1 }).Encode());
        Should.Throw<ProtocolException>(() => new BlobContainerStatisticsMessage(new() { BlobCount = 1 }).Encode());
        Should.Throw<ProtocolException>(() => new BlobContainerStatisticsMessage(new() { LastModified = DateTimeOffset.UnixEpoch }).Encode());
    }

    private static async Task VerifyFrameAsync(BlobProtocolMessageType type, byte[] payload, string hex)
    {
        using var stream = new MemoryStream();
        await using var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true);
        await writer.WriteFrameAsync(new((ProtocolMessageType)type, payload), CancellationToken.None);
        stream.ToArray().ShouldBe(Convert.FromHexString(hex));
    }
}
