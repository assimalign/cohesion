using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol.Tests;

public sealed class KeyValueFunctionListingCodecTests
{
    [Fact(DisplayName = "Cohesion Test [KeyValuePair.Protocol] - Function listing has an empty request and a fixed frame identifier")]
    public async Task ListFunctions_EmptyRequest_ShouldPreserveFrameBytes()
    {
        using var stream = new MemoryStream();
        await using var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true);
        var request = new KeyValueListFunctionsMessage();

        await writer.WriteFrameAsync(new((ProtocolMessageType)KeyValueProtocolMessageType.ListFunctions, request.Encode()),
            CancellationToken.None);

        stream.ToArray().ShouldBe(new byte[] { 0, 0, 0, 0, 68 });
        KeyValueListFunctionsMessage.Decode([]);
        Should.Throw<ProtocolException>(() => KeyValueListFunctionsMessage.Decode([0]));
        Should.Throw<ProtocolException>(() => KeyValueListFunctionsMessage.Decode("other-database"u8));
    }

    [Fact(DisplayName = "Cohesion Test [KeyValuePair.Protocol] - ListFunctions accepts an empty agreement")]
    public async Task ListFunctions_EmptyAgreement_ShouldRoundTrip()
    {
        using var stream = new MemoryStream();
        await using (var writer = ProtocolFrameWriter.Create(stream, leaveOpen: true))
        {
            await writer.WriteFrameAsync(new((ProtocolMessageType)KeyValueProtocolMessageType.ListFunctions, ReadOnlyMemory<byte>.Empty),
                CancellationToken.None);
        }
        stream.Position = 0;
        await using var channel = new ProtocolChannel(stream, KeyValueProtocol.Family, leaveOpen: true);
        channel.Negotiate(ProtocolVersion.Current, []).Capabilities.ShouldBeEmpty();
        var frame = (await channel.Reader.ReadFrameAsync(CancellationToken.None)).ShouldNotBeNull();
        frame.Type.ShouldBe((ProtocolMessageType)KeyValueProtocolMessageType.ListFunctions);
        frame.Payload.IsEmpty.ShouldBeTrue();
    }
}
