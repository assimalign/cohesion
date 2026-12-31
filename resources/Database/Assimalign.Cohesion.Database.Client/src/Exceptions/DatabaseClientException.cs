using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Client;

/// <summary>
/// Thrown when a client operation fails: a failed dial, a server error frame, a broken
/// connection mid-exchange, or invalid connection settings.
/// </summary>
/// <remarks>
/// Server-reported failures carry the wire's stable <see cref="ProtocolErrorCode"/>
/// in <see cref="Code"/>. A failed dial uses <see cref="ProtocolErrorCode.ConnectionFailure"/>
/// and keeps the transport's exception as <see cref="Exception.InnerException"/>; other
/// client-local failures (settings, a transport broken after the dial, in the handshake or in
/// an exchange) use <see cref="ProtocolErrorCode.Internal"/>, and a broken transport keeps its
/// exception (an <see cref="System.IO.IOException"/>, a
/// <see cref="System.Net.Sockets.SocketException"/>, a connection reset or abort) as the inner
/// exception too. No server sends <see cref="ProtocolErrorCode.ConnectionFailure"/>: an error
/// frame that carries it is a <see cref="ProtocolErrorCode.ProtocolViolation"/>.
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class DatabaseClientException : Exception
{
    /// <summary>
    /// Initializes a client failure with a snapshot of the server diagnostics.
    /// </summary>
    /// <param name="code">The server or client-local protocol code.</param>
    /// <param name="message">The failure description.</param>
    /// <param name="diagnostics">The diagnostics, empty when none were supplied.</param>
    /// <param name="innerException">The underlying cause, if any.</param>
    /// <exception cref="ArgumentNullException">The diagnostics are null.</exception>
    protected DatabaseClientException(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        : base(message, innerException is DatabaseClientException client ? client.InnerException : innerException)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Code = code;
        Diagnostics = diagnostics.Count switch
        {
            0 => [],
            1 => Array.AsReadOnly(new[] { diagnostics[0] }),
            _ => ClientDiagnostics.Snapshot(diagnostics),
        };
    }

    /// <summary>
    /// Gets the wire error code of the failure.
    /// </summary>
    public ProtocolErrorCode Code { get; }

    /// <summary>
    /// Gets the read-only diagnostics in source order, empty when none were supplied.
    /// </summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}
