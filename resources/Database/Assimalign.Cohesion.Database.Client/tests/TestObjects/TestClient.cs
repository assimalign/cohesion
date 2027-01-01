using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

// Deviates from the repo RootNamespace rule per design decision: protocol tests link this
// application client from Database.Client.Tests to drive exchanges outside the model APIs.
namespace Assimalign.Cohesion.Database.Client.Tests;

internal sealed class TestClientOptions : DatabaseClientOptions
{
    internal required ProtocolMessageFamily Family { get; init; }
    internal Func<TestConnection>? CreateConnection { get; init; }
}

internal sealed class TestClient : DatabaseClient
{
    private readonly Func<TestConnection>? _createConnection;

    private TestClient(TestClientOptions options)
        : base(options, options.Family)
    {
        _createConnection = options.CreateConnection;
    }

    internal static TestClient Create(TestClientOptions options) => new(options);

    public new async ValueTask<TestConnection> ConnectAsync(CancellationToken cancellationToken = default)
        => (TestConnection)await base.ConnectAsync(cancellationToken).ConfigureAwait(false);

    protected override DatabaseConnection CreateConnectionCore()
        => _createConnection is null ? new TestConnection() : _createConnection();

    protected override DatabaseClientException CreateExceptionCore(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        => new TestClientException(code, message, diagnostics, innerException);
}

internal sealed class TestConnection : DatabaseConnection
{
    public new ValueTask<TResult> ExecuteAsync<TResult>(DatabaseProtocolExchange<TResult> exchange,
        CancellationToken cancellationToken = default) => base.ExecuteAsync(exchange, cancellationToken);

    public new ValueTask<Stream> ExecuteStreamingAsync(DatabaseStreamingExchange exchange,
        CancellationToken cancellationToken = default) => base.ExecuteStreamingAsync(exchange, cancellationToken);
}

internal sealed class TestClientException : DatabaseClientException
{
    internal TestClientException(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic>? diagnostics = null, Exception? innerException = null)
        : base(code, message, diagnostics ?? [], innerException)
    {
    }
}
