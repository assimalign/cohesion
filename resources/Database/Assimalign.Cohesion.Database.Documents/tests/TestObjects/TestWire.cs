using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from RootNamespace to bind the shared wire tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

internal static partial class TestWire
{
    private static ProtocolMessageFamily Family => DocumentProtocol.Family;
    private static DocumentDatabaseEngineBuilder CreateBuilder() => DocumentDatabaseEngine.CreateBuilder("wire");

    // The smallest request that uses the database.
    internal static ProtocolFrame Request { get; } = new((ProtocolMessageType)DocumentProtocolMessageType.Execute, DocumentProtocolExecuteMessage.Create("SELECT 1 AS n FROM [1] AS o").Encode());

    internal static (ProtocolFrame Request, ProtocolMessageType Error, bool Ready) FailedRequest
        => (new ProtocolFrame(Request.Type, DocumentProtocolExecuteMessage.Create("???").Encode()),
            (ProtocolMessageType)DocumentProtocolMessageType.Failure, true);

    internal static ValueTask<(ProtocolFrame Request, ProtocolMessageType Row, ProtocolMessageType Last)> PrepareQueryAsync(
        DatabaseServerSession session, WireRows rows, CancellationToken token)
    {
        ((DocumentDatabaseServerSession)session).RowsOverride = rows.RepeatAsync;
        return ValueTask.FromResult((Request, (ProtocolMessageType)DocumentProtocolMessageType.Document,
            ProtocolMessageType.Ready));
    }

    internal static ValueTask WriteErrorAsync(DatabaseServerSession session, string message, CancellationToken token)
        => WriteErrorAsync((DocumentDatabaseServerSession)session, ProtocolErrorCode.ExecutionFailure, message, token);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteErrorAsync")]
    private static extern ValueTask WriteErrorAsync(DocumentDatabaseServerSession session, ProtocolErrorCode code,
        string message, CancellationToken token);
}
