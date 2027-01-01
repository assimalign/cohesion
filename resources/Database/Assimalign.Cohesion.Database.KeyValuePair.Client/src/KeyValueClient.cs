using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client;

/// <summary>
/// A pooling key-value client: hands out typed connections to one key-value database on one server,
/// reusing authenticated sessions across connects.
/// </summary>
/// <remarks>
/// The typed key-value surface layers over the shared <see cref="DatabaseClient"/> core: it adds
/// point and range operations with etag-conditional writes, a key-value-scoped error surface, and a
/// telemetry hook, and delegates pooling, framing, and the wire handshake to the core. Disposing the
/// client closes every pooled connection.
/// </remarks>
public sealed class KeyValueClient : DatabaseClient
{
    private readonly KeyValueClientObserver? _observer;

    private KeyValueClient(KeyValueClientOptions options)
        : base(options, KeyValueProtocol.Family)
    {
        _observer = options.Observer;
    }

    /// <summary>
    /// Creates a pooling key-value client from options. Connections dial lazily —
    /// creation performs no I/O.
    /// </summary>
    /// <param name="options">The composition options. Requires settings with a database and endpoint, and a connection factory.</param>
    /// <returns>The client.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown when the options carry no settings or no connection factory, or the settings are invalid.</exception>
    public static KeyValueClient Create(KeyValueClientOptions options) => new(options);

    /// <summary>
    /// Rents an open, authenticated typed connection from the pool, dialing and
    /// handshaking a new one when none is idle and the pool is under its limit.
    /// Waits when the pool is exhausted.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token for the operation, including the wait for a free slot.</param>
    /// <returns>An open typed connection; dispose it to return it to the pool.</returns>
    /// <exception cref="ObjectDisposedException">Thrown when the client, or an object its connection factory needs, is disposed.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> cancels the wait for a slot, the dial or the handshake.</exception>
    /// <exception cref="KeyValueClientException">
    /// The dial failed: <see cref="KeyValueClientErrorKind.ConnectionFailure"/> with
    /// <see cref="ProtocolErrorCode.ConnectionFailure"/>. Or the handshake failed: the server's
    /// code, or <see cref="ProtocolErrorCode.Internal"/> when the transport broke during it. The
    /// inner exception is the transport's.
    /// </exception>
    public new async ValueTask<KeyValueConnection> ConnectAsync(CancellationToken cancellationToken = default)
        => (KeyValueConnection)await base.ConnectAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override DatabaseConnection CreateConnectionCore() => new KeyValueConnection(_observer);

    /// <inheritdoc />
    protected override DatabaseClientException CreateExceptionCore(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        => new KeyValueClientException(code, message, diagnostics, innerException);
}
