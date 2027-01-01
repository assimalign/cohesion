using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Protocol;
using Assimalign.Cohesion.Database.Protocol;

// Deviates from RootNamespace to bind the shared wire tests to this model.
namespace Assimalign.Cohesion.Database.Tests;

internal static partial class TestWire
{
    private static ProtocolMessageFamily Family => SqlProtocol.Family;
    private static SqlDatabaseEngineBuilder CreateBuilder() => SqlDatabaseEngine.CreateBuilder("wire");

    // The smallest request that uses the database.
    internal static ProtocolFrame Request { get; } = new((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT 1").Encode());

    internal static (ProtocolFrame Request, ProtocolMessageType Error, bool Ready) FailedRequest
        => (new ProtocolFrame(Request.Type, ProtocolExecuteMessage.Create("???").Encode()),
            ProtocolMessageType.Error, true);

    internal static ValueTask<(ProtocolFrame Request, ProtocolMessageType Row, ProtocolMessageType Last)> PrepareQueryAsync(
        DatabaseServerSession session, WireRows rows, CancellationToken token)
    {
        ((SqlDatabaseServerSession)session).RowsOverride = rows.RepeatAsync;
        return ValueTask.FromResult((Request, (ProtocolMessageType)SqlProtocolMessageType.ResultRow,
            ProtocolMessageType.Ready));
    }

    internal static ValueTask WriteErrorAsync(DatabaseServerSession session, string message, CancellationToken token)
        => WriteErrorAsync((SqlDatabaseServerSession)session, ProtocolErrorCode.ExecutionFailure, message, token);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteErrorAsync")]
    private static extern ValueTask WriteErrorAsync(SqlDatabaseServerSession session, ProtocolErrorCode code,
        string message, CancellationToken token);
}
