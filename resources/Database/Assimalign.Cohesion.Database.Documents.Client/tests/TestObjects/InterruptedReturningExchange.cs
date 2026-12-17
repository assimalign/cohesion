using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

internal sealed class InterruptedReturningExchange : DatabaseProtocolExchange<long>
{
    internal InterruptedReturningExchange() : base(DocumentProtocol.Family, transactionStatus: true)
    {
    }

    protected override async ValueTask<long> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer,
        CancellationToken cancellationToken)
    {
        var request = DocumentProtocolExecuteMessage.Create("UPDATE items SET n = n + 10 RETURNING n");
        await writer.WriteFrameAsync(new((ProtocolMessageType)DocumentProtocolMessageType.Execute, request.Encode()), cancellationToken);
        await writer.FlushAsync(cancellationToken);

        var header = (await reader.ReadFrameAsync(cancellationToken)).ShouldNotBeNull();
        header.Type.ShouldBe((ProtocolMessageType)DocumentProtocolMessageType.ResultHeader);
        DocumentProtocolResultHeaderMessage.Decode(header.Payload.Span).Columns.ShouldHaveSingleItem();
        var row = (await reader.ReadFrameAsync(cancellationToken)).ShouldNotBeNull();
        row.Type.ShouldBe((ProtocolMessageType)DocumentProtocolMessageType.Document);
        _ = DocumentProtocolResultMessage.Decode(row.Payload.Span);
        var complete = (await reader.ReadFrameAsync(cancellationToken)).ShouldNotBeNull();
        complete.Type.ShouldBe((ProtocolMessageType)DocumentProtocolMessageType.Complete);
        DocumentProtocolCompleteMessage.Decode(complete.Payload.Span).ShouldBe(new DocumentProtocolCompleteMessage(1, 1));
        throw new ProtocolException("Injected client failure after receiving Complete.");
    }
}
