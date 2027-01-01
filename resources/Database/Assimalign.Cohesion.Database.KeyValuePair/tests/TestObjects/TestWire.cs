using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from RootNamespace to bind the shared wire tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

internal static partial class TestWire
{
    private static ProtocolMessageFamily Family => KeyValueProtocol.Family;
    private static KeyValueDatabaseEngineBuilder CreateBuilder() => KeyValueDatabaseEngine.CreateBuilder("wire");

    // The smallest request that uses the database.
    internal static ProtocolFrame Request { get; } = new((ProtocolMessageType)KeyValueProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SCAN").Encode());

    internal static (ProtocolFrame Request, ProtocolMessageType Error, bool Ready) FailedRequest
        => (new ProtocolFrame(Request.Type, ProtocolExecuteMessage.Create("???").Encode()),
            ProtocolMessageType.Error, false);

    internal static ValueTask<(ProtocolFrame Request, ProtocolMessageType Row, ProtocolMessageType Last)> PrepareQueryAsync(
        DatabaseServerSession session, WireRows rows, CancellationToken token)
    {
        ((KeyValueDatabaseServerSession)session).RowsOverride = rows.RepeatAsync;
        var command = new ProtocolExecuteMessage("PUT @k @v", new Dictionary<string, byte[]>
        {
            ["k"] = DatabaseValueCodec.EncodeComponent(new byte[] { 1 }),
            ["v"] = DatabaseValueCodec.EncodeComponent(new byte[] { 2 })
        });
        var query = new ProtocolFrame(Request.Type, command.Encode());
        return ValueTask.FromResult((query, (ProtocolMessageType)KeyValueProtocolMessageType.ResultRow,
            (ProtocolMessageType)KeyValueProtocolMessageType.ResultComplete));
    }

    internal static ValueTask WriteErrorAsync(DatabaseServerSession session, string message, CancellationToken token)
        => WriteErrorAsync((KeyValueDatabaseServerSession)session, ProtocolErrorCode.ExecutionFailure, message, token);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteErrorAsync")]
    private static extern ValueTask WriteErrorAsync(KeyValueDatabaseServerSession session, ProtocolErrorCode code,
        string message, CancellationToken token, IReadOnlyList<Diagnostic>? diagnostics = null);
}
