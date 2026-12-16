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
    [Theory(DisplayName = "Cohesion Test [KeyValuePair.Protocol] - Statistics needs its own capability and round trips with an empty payload")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statistics_NegotiatedFrame_ShouldRequireTheStatisticsCapability(bool negotiate)
    {
        var capability = KeyValueProtocol.Family.Capabilities.Single(item => item.Name == "keyvaluepair.statistics");
        capability.MessageTypes.ShouldBe(new byte[] { 65 });
        using var stream = new MemoryStream();
        await using (var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true))
        {
            await writer.WriteFrameAsync(new((ProtocolMessageType)KeyValueProtocolMessageType.Statistics,
                new KeyValueStatisticsMessage().Encode()), CancellationToken.None);
        }

        stream.ToArray().ShouldBe(new byte[] { 0, 0, 0, 0, 65 });
        stream.Position = 0;
        await using var channel = new ProtocolChannel(stream, KeyValueProtocol.Family, leaveOpen: true);
        var agreement = channel.Negotiate(ProtocolVersion.Current, negotiate ? [capability.Name] : ["keyvaluepair.function-list"]);

        if (!negotiate)
        {
            await Should.ThrowAsync<ProtocolException>(async () => await channel.Reader.ReadFrameAsync(CancellationToken.None));
            return;
        }

        agreement.Capabilities.ShouldHaveSingleItem().ShouldBe(capability.Name);
        var frame = (await channel.Reader.ReadFrameAsync(CancellationToken.None)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)KeyValueProtocolMessageType.Statistics);
        KeyValueStatisticsMessage.Decode(frame.Payload.Span).Encode().ShouldBeEmpty();
        Should.Throw<ProtocolException>(() => KeyValueStatisticsMessage.Decode([0]));
        Should.Throw<ProtocolException>(() => KeyValueStatisticsMessage.Decode("another-database"u8));
    }
}
