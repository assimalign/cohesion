using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from RootNamespace to bind the shared wire tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

internal static partial class TestWire
{
    private static ProtocolMessageFamily Family => GraphProtocol.Family;
    private static GraphDatabaseEngineBuilder CreateBuilder() => GraphDatabaseEngine.CreateBuilder("wire");

    // The smallest request that uses the database.
    internal static ProtocolFrame Request { get; } = new((ProtocolMessageType)GraphProtocolMessageType.Execute, GraphProtocolExecuteMessage.Create("RETURN 1 AS n").Encode());

    internal static (ProtocolFrame Request, ProtocolMessageType Error, bool Ready) FailedRequest
        => (new ProtocolFrame(Request.Type, GraphProtocolExecuteMessage.Create("???").Encode()),
            ProtocolMessageType.Error, true);

    internal static ValueTask<(ProtocolFrame Request, ProtocolMessageType Row, ProtocolMessageType Last)> PrepareQueryAsync(
        DatabaseServerSession session, WireRows rows, CancellationToken token)
    {
        ((GraphDatabaseServerSession)session).RowsOverride = rows.RepeatAsync;
        return ValueTask.FromResult((Request, (ProtocolMessageType)GraphProtocolMessageType.ResultRow,
            ProtocolMessageType.Ready));
    }

    internal static ValueTask WriteErrorAsync(DatabaseServerSession session, string message, CancellationToken token)
        => WriteErrorAsync((GraphDatabaseServerSession)session, ProtocolErrorCode.ExecutionFailure, message, token);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteErrorAsync")]
    private static extern ValueTask WriteErrorAsync(GraphDatabaseServerSession session, ProtocolErrorCode code,
        string message, CancellationToken token);
}
