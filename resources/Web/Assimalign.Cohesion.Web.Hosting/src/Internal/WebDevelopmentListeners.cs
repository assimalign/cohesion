using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Http.Connections;

namespace Assimalign.Cohesion.Web.Hosting.Internal;

// Only the hosting factories see both their options and the listener they create.
// Borrow those listeners during server construction and read their ports after binding.
[DebuggerDisplay("WebDevelopmentListeners")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class WebDevelopmentListeners
{
    private static readonly ConditionalWeakTable<HttpConnectionListenerOptions, WebDevelopmentListeners> _pending = new();
    private readonly List<(IDuplexConnectionListener Listener, string Scheme)> _streams = [];
    private readonly List<IMultiplexedConnectionListener> _http3 = [];

    internal static WebDevelopmentListeners Begin(HttpConnectionListenerOptions options)
    {
        var listeners = new WebDevelopmentListeners();
        _pending.Add(options, listeners);
        return listeners;
    }

    internal static void End(HttpConnectionListenerOptions options) => _pending.Remove(options);

    internal static IDuplexConnectionListener Record(HttpConnectionListenerOptions options, IDuplexConnectionListener listener)
    {
        if (_pending.TryGetValue(options, out var listeners))
        {
            string scheme = listener.Capabilities.Security == ConnectionSecurity.Tls ? "https" : "http";
            listeners._streams.Add((listener, scheme));
        }
        return listener;
    }

    internal static IMultiplexedConnectionListener Record(HttpConnectionListenerOptions options, IMultiplexedConnectionListener listener)
    {
        if (_pending.TryGetValue(options, out var listeners))
        {
            listeners._http3.Add(listener);
        }
        return listener;
    }

    internal void AddBoundUrls(List<string> endpoints)
    {
        foreach (var (listener, scheme) in _streams)
        {
            if (listener.EndPoint is IPEndPoint ip)
            {
                endpoints.Add(DevelopmentFileFormat.FormatEndpoint(scheme, ip));
            }
        }
        foreach (var listener in _http3)
        {
            if (listener.EndPoint is IPEndPoint ip)
            {
                endpoints.Add(DevelopmentFileFormat.FormatEndpoint("https", ip));
            }
        }
    }

    private sealed class DebugView
    {
        public DebugView(WebDevelopmentListeners value) { _ = value; }
    }
}
