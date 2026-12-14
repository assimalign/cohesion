using System;
using System.Collections.Generic;
using Assimalign.Cohesion.Database.Protocol;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Blob.Client;

/// <summary>
/// A Blob client operation failed. A failure after a wire exchange starts closes the connection.
/// </summary>
public sealed class BlobClientException : Exception
{
    /// <summary>Gets the read-only diagnostics collection, which is always empty for this model.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; } = Array.Empty<Diagnostic>();

    /// <summary>Creates an exception preserving a server or client-local wire error code.</summary>
    /// <param name="code">The server code, or the corresponding client-local code.</param>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying failure, when available.</param>
    public BlobClientException(ProtocolErrorCode code, string message, Exception? innerException = null)
        : base(message, innerException) => Code = code;

    /// <summary>Gets the stable wire error code.</summary>
    public ProtocolErrorCode Code { get; }

    /// <summary>
    /// Gets whether the client refused the operation before sending it because the server did not negotiate a required capability.
    /// </summary>
    public bool IsCapabilityMissing { get; internal init; }
}
