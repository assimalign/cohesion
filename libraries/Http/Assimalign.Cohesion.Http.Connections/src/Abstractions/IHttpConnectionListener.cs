using System.Collections.Generic;
using System.Net;

using Assimalign.Cohesion.Connections;

namespace Assimalign.Cohesion.Http.Connections;

/// <summary>
/// Accepts transport connections and projects them into protocol-specific HTTP connections.
/// </summary>
public interface IHttpConnectionListener : IConnectionListener<IHttpConnection>
{
    /// <summary>
    /// Gets the HTTP protocols served by this listener.
    /// </summary>
    HttpProtocol Protocols { get; }

    /// <summary>
    /// Gets a snapshot of the configured transport endpoints and their HTTP schemes for direct connections.
    /// </summary>
    /// <value>
    /// One <c>(EndPoint, Scheme)</c> pair per listener. Stream listeners precede HTTP/3 listeners,
    /// with registration order preserved within each group.
    /// </value>
    /// <remarks>
    /// After <see cref="IConnectionListener.BindAsync"/> completes, the snapshot contains the bound
    /// addresses, including the assigned ports for listeners configured with port zero.
    /// A stream listener uses <see cref="HttpScheme.Https"/> when its transport reports TLS and
    /// <see cref="HttpScheme.Http"/> otherwise. HTTP/3 always uses <see cref="HttpScheme.Https"/>.
    /// Schemes supplied by requests or proxies do not affect these values.
    /// </remarks>
    IReadOnlyList<(EndPoint EndPoint, HttpScheme Scheme)> EndPoints { get; }
}
