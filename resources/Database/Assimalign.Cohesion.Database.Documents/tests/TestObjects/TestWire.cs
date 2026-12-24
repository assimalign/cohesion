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

    internal static ValueTask WriteErrorAsync(DatabaseServerSession session, string message, CancellationToken token)
        => WriteErrorAsync((DocumentDatabaseServerSession)session, ProtocolErrorCode.ExecutionFailure, message, token);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "WriteErrorAsync")]
    private static extern ValueTask WriteErrorAsync(DocumentDatabaseServerSession session, ProtocolErrorCode code,
        string message, CancellationToken token);
}
