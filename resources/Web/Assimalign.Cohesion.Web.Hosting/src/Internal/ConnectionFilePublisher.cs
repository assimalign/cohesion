using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Http;
using Assimalign.Cohesion.Web.Routing;
using Assimalign.Cohesion.Web.Routing.Metadata;
using Assimalign.Cohesion.Web.Server;

namespace Assimalign.Cohesion.Web.Hosting.Internal;

[DebuggerDisplay("ConnectionFilePublisher")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ConnectionFilePublisher : RunFilePublisher<WebApplicationContext>
{
    private static long _lastSequence = -1;

    internal ConnectionFilePublisher(string directory)
        : base(directory, "web", Interlocked.Increment(ref _lastSequence))
    {
    }

    internal IRouterFeature? Routing { get; set; }

    protected override Lock Gate { get; } = new();
    protected override string DirectoryLinkMessage => ErrorMessages.ConnectionDirectoryLink;
    protected override string FileTooLargeMessage => ErrorMessages.ConnectionFileTooLarge;

    protected override (string? Environment, ConnectionResource[] Resources) Capture(WebApplicationContext context)
    {
        var endpoints = new List<string>();
        foreach (WebApplicationServer server in context.Servers.OfType<WebApplicationServer>())
        {
            foreach (var (endpoint, scheme) in server.EndPoints)
            {
                if (endpoint is IPEndPoint ip)
                {
                    endpoints.Add(ConnectionFile.FormatEndpoint(scheme == HttpScheme.Https ? "https" : "http", ip));
                }
            }
        }
        if (endpoints.Count == 0) { return (null, []); }

        var routes = new List<WebRoute>();
        var documents = new List<OpenApiRoute>();
        bool truncated = false;
        // Keep scanning for document routes after the ordinary route limit.
        foreach (IRouterRoute route in Routing?.Router.Routes ?? [])
        {
            string pattern = route.Pattern?.RawText ?? string.Empty;
            if (route.Metadata.GetMetadata<OpenApiDocumentMetadata>() is { } document)
            {
                documents.Add(new OpenApiRoute(pattern, document.Format));
            }
            else if (routes.Count == ConnectionFile.MaxRoutes)
            {
                truncated = true;
            }
            else
            {
                string? name = route.Metadata.GetMetadata<RouteNameMetadata>()?.RouteName;
                routes.Add(new WebRoute([.. route.Methods.Select(method => method.ToString().ToUpperInvariant())], pattern, name));
            }
        }

        return (context.Environment.Name, [new WebResource([.. endpoints], [.. routes], [.. documents], truncated)]);
    }

    protected override void Published(FileInfo file, int resourceCount)
        => WebHostingEventSource.Log.ConnectionFilePublished(file, resourceCount);

    protected override void Removed(FileInfo file)
        => WebHostingEventSource.Log.ConnectionFileRemoved(file);

    protected override void Failed(string operation, Exception exception, string directory)
        => WebHostingEventSource.Log.ConnectionFileFailed(operation, exception, directory);

    private sealed class DebugView
    {
        public DebugView(ConnectionFilePublisher value) { _ = value; }
    }
}
