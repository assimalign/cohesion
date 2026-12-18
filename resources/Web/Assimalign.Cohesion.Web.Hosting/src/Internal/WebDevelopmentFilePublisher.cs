using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Web.Routing;
using Assimalign.Cohesion.Web.Routing.Metadata;
using Assimalign.Cohesion.Web.Server;

namespace Assimalign.Cohesion.Web.Hosting.Internal;

[DebuggerDisplay("WebDevelopmentFilePublisher")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class WebDevelopmentFilePublisher : DevelopmentFilePublisher<WebApplicationContext>
{
    private static long _lastSequence = -1;

    internal WebDevelopmentFilePublisher(string root)
        : base(root, "web", Interlocked.Increment(ref _lastSequence))
    {
    }

    internal IRouterFeature? Routing { get; set; }

    internal Dictionary<WebApplicationServer, WebDevelopmentListeners> Listeners { get; } = new();

    protected override Lock Gate { get; } = new();

    protected override string DirectoryLinkMessage => ErrorMessages.DevelopmentDirectoryLink;

    protected override string FileTooLargeMessage => ErrorMessages.DevelopmentFileTooLarge;

    protected override (string? Environment, DevelopmentFile[] Files) Collect(WebApplicationContext context)
    {
        List<string> endpoints = CollectEndpoints(context);
        if (endpoints.Count == 0) { return (null, []); }

        var web = new WebDevelopmentFile([.. endpoints], CollectRoutes(out var documents, out bool truncated),
            documents, truncated);

        // Later files from this host go here, for example an OpenAPI document snapshot.
        byte[] content = web.Serialize();
        if (!WebDevelopmentFile.TryParse(content, out _)) { throw new IOException(FileTooLargeMessage); }
        return (context.Environment.Name, [new DevelopmentFile(WebDevelopmentFile.FileName, content)]);
    }

    protected override void Published(DirectoryInfo folder, int fileCount)
        => WebHostingEventSource.Log.DevelopmentFilesPublished(folder, fileCount);

    protected override void Removed(DirectoryInfo folder)
        => WebHostingEventSource.Log.DevelopmentFilesRemoved(folder);

    protected override void Failed(string operation, Exception exception, string root)
        => WebHostingEventSource.Log.DevelopmentFilesFailed(operation, exception, root);

    private List<string> CollectEndpoints(WebApplicationContext context)
    {
        var endpoints = new List<string>();
        foreach (WebApplicationServer server in context.Servers.OfType<WebApplicationServer>())
        {
            if (Listeners.TryGetValue(server, out var listeners))
            {
                listeners.AddBoundUrls(endpoints);
            }
        }
        return endpoints;
    }

    private WebRoute[] CollectRoutes(out OpenApiRoute[] documents, out bool truncated)
    {
        var routes = new List<WebRoute>();
        var openApi = new List<OpenApiRoute>();
        truncated = false;
        // Keep scanning for document routes after the ordinary route limit.
        foreach (IRouterRoute route in Routing?.Router.Routes ?? [])
        {
            string pattern = route.Pattern?.RawText ?? string.Empty;
            if (route.Metadata.GetMetadata<OpenApiDocumentMetadata>() is { } document)
            {
                openApi.Add(new OpenApiRoute(pattern, document.Format));
            }
            else if (routes.Count == WebDevelopmentFile.MaxRoutes)
            {
                truncated = true;
            }
            else
            {
                string? name = route.Metadata.GetMetadata<RouteNameMetadata>()?.RouteName;
                routes.Add(new WebRoute([.. route.Methods.Select(method => method.ToString().ToUpperInvariant())], pattern, name));
            }
        }

        documents = [.. openApi];
        return [.. routes];
    }

    private sealed class DebugView
    {
        public DebugView(WebDevelopmentFilePublisher value) { _ = value; }
    }
}
