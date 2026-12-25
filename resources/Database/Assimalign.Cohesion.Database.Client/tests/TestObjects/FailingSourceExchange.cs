using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client.Tests;

/// <summary>
/// Sends its request and waits for the peer's reply, then fails as an upload does whose source
/// stream breaks.
/// </summary>
internal sealed class FailingSourceExchange : DatabaseProtocolExchange<bool>
{
    private readonly Task _reply;
    private readonly IOException _failure;

    internal FailingSourceExchange(Task reply, IOException failure)
        : base(StreamingClientTestHarness.Family)
    {
        _reply = reply;
        _failure = failure;
    }

    protected override async ValueTask<bool> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
        CancellationToken cancellationToken)
    {
        await writer.WriteFrameAsync(new((ProtocolMessageType)64, ReadOnlyMemory<byte>.Empty), cancellationToken);
        await writer.FlushAsync(cancellationToken);
        await _reply.WaitAsync(cancellationToken);
        throw _failure;
    }
}
