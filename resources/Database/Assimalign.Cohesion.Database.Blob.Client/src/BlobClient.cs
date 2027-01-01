using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Blob.Client;

/// <summary>Owns a pool of authenticated connections to one Blob database.</summary>
/// <remarks>
/// It layers the Blob transfer surface over the shared <see cref="DatabaseClient"/> core, which owns
/// pooling, framing and the wire handshake. Dispose rented connections before disposing the client.
/// </remarks>
public sealed class BlobClient : DatabaseClient
{
    private BlobClient(BlobClientOptions options)
        : base(options, BlobProtocol.Family)
    {
    }

    /// <summary>Creates a client without opening any connections.</summary>
    /// <param name="options">The connection settings and transport factory.</param>
    /// <returns>A client whose connections bind to the configured database during handshake.</returns>
    /// <exception cref="ArgumentNullException">The options are null.</exception>
    /// <exception cref="ArgumentException">The settings or factory are absent or invalid.</exception>
    public static BlobClient Create(BlobClientOptions options) => new(options);

    /// <summary>Rents an authenticated connection, waiting for a free pool slot when necessary.</summary>
    /// <param name="cancellationToken">Cancellation token for pool acquisition and handshake.</param>
    /// <returns>A connection that returns its lease when disposed.</returns>
    /// <exception cref="BlobClientException">
    /// The dial failed (<see cref="ProtocolErrorCode.ConnectionFailure"/>) or the handshake failed: the
    /// server's code, or <see cref="ProtocolErrorCode.Internal"/> when the transport broke during it.
    /// The inner exception is the transport's.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The client, or an object its connection factory needs, is disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> cancels the wait for a slot, the dial or the handshake.</exception>
    public new async ValueTask<BlobConnection> ConnectAsync(CancellationToken cancellationToken = default)
        => (BlobConnection)await base.ConnectAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override DatabaseConnection CreateConnectionCore() => new BlobConnection();

    /// <inheritdoc />
    protected override DatabaseClientException CreateExceptionCore(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        => new BlobClientException(code, message, diagnostics, innerException);
}
