using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Sends two parts of a request before reading the response. The peer can start replying
/// while the second part is still in flight.
/// </summary>
internal sealed class TwoFrameExchange : DatabaseProtocolExchange<bool>
{
    internal TwoFrameExchange()
        : base(StreamingClientTestHarness.Family)
    {
    }

    protected override async ValueTask<bool> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
        CancellationToken cancellationToken)
    {
        await writer.WriteFrameAsync(new((ProtocolMessageType)64, ReadOnlyMemory<byte>.Empty), cancellationToken);
        await writer.FlushAsync(cancellationToken);
        await writer.WriteFrameAsync(new((ProtocolMessageType)66, ReadOnlyMemory<byte>.Empty), cancellationToken);
        await writer.FlushAsync(cancellationToken);
        return (await reader.ReadFrameAsync(cancellationToken))?.Type == (ProtocolMessageType)67;
    }
}
