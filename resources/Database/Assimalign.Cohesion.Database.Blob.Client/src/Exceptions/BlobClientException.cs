using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Blob.Client;

/// <summary>
/// A Blob client operation failed. A failure after a wire exchange starts closes the connection.
/// </summary>
public sealed class BlobClientException : DatabaseClientException
{
    /// <summary>Creates an exception preserving a server or client-local wire error code.</summary>
    /// <param name="code">The server code, or the corresponding client-local code.</param>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying failure, when available.</param>
    public BlobClientException(ProtocolErrorCode code, string message, Exception? innerException = null)
        : base(code, message, (innerException as DatabaseClientException)?.Diagnostics ?? [], innerException)
    {
    }

    internal BlobClientException(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        : base(code, message, diagnostics, innerException)
    {
    }
}
