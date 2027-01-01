using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Client;

/// <summary>A pooled client for OQL, document mutations and collection operations.</summary>
/// <remarks>
/// It layers the document surface over the shared <see cref="DatabaseClient"/> core, which owns pooling,
/// framing and the wire handshake. Disposing the client closes every pooled connection.
/// </remarks>
public sealed class DocumentClient : DatabaseClient
{
    private DocumentClient(DocumentClientOptions options)
        : base(options, DocumentProtocol.Family)
    {
    }

    /// <summary>Creates a document client that opens connections on demand.</summary>
    /// <param name="options">The database settings and transport factory.</param>
    /// <returns>A pooling document client.</returns>
    /// <exception cref="ArgumentNullException">The options are null.</exception>
    /// <exception cref="ArgumentException">The settings or factory are absent or invalid.</exception>
    public static DocumentClient Create(DocumentClientOptions options) => new(options);

    /// <summary>Rents an authenticated connection bound to the configured database.</summary>
    /// <param name="cancellationToken">Cancellation token for connecting.</param>
    /// <returns>The rented connection; dispose it to return its session.</returns>
    /// <exception cref="ObjectDisposedException">The client, or an object its connection factory needs, is disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> cancels the wait for a slot, the dial or the handshake.</exception>
    /// <exception cref="DocumentClientException">
    /// The dial failed (<see cref="ProtocolErrorCode.ConnectionFailure"/>) or the handshake failed: the
    /// server's code, or <see cref="ProtocolErrorCode.Internal"/> when the transport broke during it.
    /// The inner exception is the transport's.
    /// </exception>
    public new async ValueTask<DocumentConnection> ConnectAsync(CancellationToken cancellationToken = default)
        => (DocumentConnection)await base.ConnectAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override DatabaseConnection CreateConnectionCore() => new DocumentConnection();

    /// <inheritdoc />
    protected override DatabaseClientException CreateExceptionCore(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        => new DocumentClientException(code, message, innerException, diagnostics);
}
