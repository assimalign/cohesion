using System.Collections.Generic;
using System.Diagnostics.Tracing;

using Assimalign.Cohesion.Http;

namespace Assimalign.Cohesion.Web.Routing.Internal;

[EventSource(Name = "Assimalign.Cohesion.Web.Routing")]
internal sealed class WebRoutingEventSource : EventSource
{
    public static readonly WebRoutingEventSource Log = new();

    private WebRoutingEventSource()
    {
    }

    [NonEvent]
    public void RouteMapped(IRouterRoute route)
    {
        if (IsEnabled(EventLevel.Verbose, EventKeywords.None))
        {
            IReadOnlyCollection<HttpMethod> methods = route.Methods;
            RouteMapped(methods.Count == 0 ? "*" : string.Join(", ", methods),
                route.Pattern?.TelemetryTemplate ?? string.Empty);
        }
    }

    [Event(1, Level = EventLevel.Verbose, Message = "Route {0} {1}")]
    private void RouteMapped(string methods, string routeTemplate)
        => WriteEvent(1, methods, routeTemplate);
}
