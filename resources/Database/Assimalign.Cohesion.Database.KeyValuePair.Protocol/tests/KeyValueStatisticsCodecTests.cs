using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol.Tests;

public sealed class KeyValueStatisticsCodecTests
{
    [Fact(DisplayName = "Cohesion Test [KeyValuePair.Protocol] - Statistics accepts an empty agreement")]
    public async Task Statistics_EmptyAgreement_ShouldRoundTrip()
    {
        using var stream = new MemoryStream();
        await using (var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true))
        {
            await writer.WriteFrameAsync(new((ProtocolMessageType)KeyValueProtocolMessageType.Statistics,
                new KeyValueStatisticsMessage().Encode()), CancellationToken.None);
        }

        stream.ToArray().ShouldBe(new byte[] { 0, 0, 0, 0, 69 });
        stream.Position = 0;
        await using var channel = new ProtocolChannel(stream, KeyValueProtocol.Family, leaveOpen: true);
        channel.Negotiate(ProtocolVersion.Current, []).Capabilities.ShouldBeEmpty();
        var frame = (await channel.Reader.ReadFrameAsync(CancellationToken.None)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)KeyValueProtocolMessageType.Statistics);
        KeyValueStatisticsMessage.Decode(frame.Payload.Span).Encode().ShouldBeEmpty();
        Should.Throw<ProtocolException>(() => KeyValueStatisticsMessage.Decode([0]));
        Should.Throw<ProtocolException>(() => KeyValueStatisticsMessage.Decode("another-database"u8));
    }
}
