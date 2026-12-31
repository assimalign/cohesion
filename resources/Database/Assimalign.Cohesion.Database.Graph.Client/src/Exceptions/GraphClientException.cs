using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Client;

/// <summary>A graph wire failure retaining its stable protocol error code.</summary>
public sealed class GraphClientException : DatabaseClientException
{
    /// <summary>Creates a graph client failure.</summary>
    /// <param name="code">The server or client-local protocol error code.</param>
    /// <param name="message">The failure description.</param>
    /// <param name="innerException">The underlying failure, when available.</param>
    public GraphClientException(ProtocolErrorCode code, string message, Exception? innerException = null)
        : base(code, message, (innerException as DatabaseClientException)?.Diagnostics ?? [], innerException)
    {
    }

    internal GraphClientException(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        : base(code, message, diagnostics, innerException)
    {
    }
}
