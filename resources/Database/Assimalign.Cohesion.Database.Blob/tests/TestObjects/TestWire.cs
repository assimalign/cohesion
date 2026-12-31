using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from RootNamespace to bind the shared wire tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

internal static partial class TestWire
{
    private static ProtocolMessageFamily Family => BlobProtocol.Family;
    private static BlobDatabaseEngineBuilder CreateBuilder() => BlobDatabaseEngine.CreateBuilder("wire");

    // The smallest request that uses the database.
    internal static ProtocolFrame Request { get; } = new((ProtocolMessageType)BlobProtocolMessageType.ListContainers, new BlobListContainersMessage().Encode());

    internal static (ProtocolFrame Request, ProtocolMessageType Error, bool Ready) FailedRequest
        => (new ProtocolFrame((ProtocolMessageType)BlobProtocolMessageType.List, new BlobListMessage("absent").Encode()),
            ProtocolMessageType.Error, false);

    internal static async ValueTask<(ProtocolFrame Request, ProtocolMessageType Row, ProtocolMessageType Last)> PrepareQueryAsync(
        DatabaseServerSession session, WireRows rows, CancellationToken token)
    {
        var server = (BlobDatabaseServerSession)session;
        var container = await server.DatabaseSession!.CreateContainerAsync("items", token);
        await using (var stream = await container.OpenWriteAsync("item", cancellationToken: token))
        {
            await stream.WriteAsync(new byte[] { 42 }, token);
        }
        server.BlobsOverride = rows.RepeatAsync;
        var query = new ProtocolFrame((ProtocolMessageType)BlobProtocolMessageType.List, new BlobListMessage("items").Encode());
        return (query, (ProtocolMessageType)BlobProtocolMessageType.Properties, (ProtocolMessageType)BlobProtocolMessageType.OperationComplete);
    }

    internal static ValueTask WriteErrorAsync(DatabaseServerSession session, string message, CancellationToken token)
        => WriteErrorAsync((BlobDatabaseServerSession)session, ProtocolErrorCode.ExecutionFailure, message, token);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteErrorAsync")]
    private static extern ValueTask WriteErrorAsync(BlobDatabaseServerSession session, ProtocolErrorCode code,
        string message, CancellationToken token);
}
