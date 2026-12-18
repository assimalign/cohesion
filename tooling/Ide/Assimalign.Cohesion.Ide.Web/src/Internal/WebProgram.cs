using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Web.Internal;

// A running program owns the last complete catalog for each expanded document.
// Completion reads those snapshots without waiting on the network.
internal sealed class WebProgram
{
    private readonly ConcurrentDictionary<ToolNodeId, ApiCatalog> _catalogs = new();
    private readonly Dictionary<ToolNodeId, OpenApiRoute> _documents = [];
    private readonly List<ToolNode> _documentNodes = [];

    internal WebProgram(string id, DevelopmentManifest manifest, WebDevelopmentFile file)
    {
        Manifest = manifest;
        File = file;
        Node = new(id, manifest.Application, "running", true, "application",
            [new("web.request.new", "New request", "connection", InvokesCommand: true)],
            file.Endpoints.FirstOrDefault(),
            [
                new("PID", manifest.ProcessId.ToString(CultureInfo.InvariantCulture)),
                new("Environment", manifest.Environment ?? ""),
                new("Cohesion version", manifest.CohesionVersion ?? ""),
                new("Endpoints", string.Join("\n", file.Endpoints))
            ], ReloadOnExpand: file.OpenApi.Length == 1);
        foreach (var document in file.OpenApi)
        {
            string key = id;
            if (file.OpenApi.Length > 1)
            {
                key = $"{id}/document/{_documents.Count}";
                _documentNodes.Add(new(key, document.Document, "collection", true, "document", [], document.Format,
                    ReloadOnExpand: true));
            }
            _documents.Add(key, document);
        }
    }

    internal DevelopmentManifest Manifest { get; }
    internal WebDevelopmentFile File { get; }
    internal ToolNode Node { get; }

    internal IEnumerable<string> Paths => _catalogs.IsEmpty
        ? File.Routes.Select(route => route.Pattern)
        : _catalogs.Values.SelectMany(catalog => catalog.Paths);

    internal async ValueTask<IReadOnlyList<ToolNode>> ChildrenAsync(ToolNodeId parent, CancellationToken cancellationToken = default)
    {
        if (_documents.TryGetValue(parent, out var document))
        {
            var catalog = await ApiCatalog.LoadAsync(parent.Value, File, document, cancellationToken).ConfigureAwait(false);
            _catalogs[parent] = catalog;
            return catalog.Children(parent)!;
        }
        if (parent == Node.Id)
        {
            if (_documentNodes.Count > 0) { return _documentNodes; }
            return _catalogs.GetOrAdd(parent, id => ApiCatalog.Routes(id.Value, File)).Children(parent)!;
        }
        foreach (var catalog in _catalogs.Values)
        {
            if (catalog.Children(parent) is { } children) { return children; }
        }
        throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
    }

    internal OpenDocumentView Open(ToolNodeId node)
    {
        if (node == Node.Id) { return new("http", Node.Id, "GET /"); }
        foreach (var catalog in _catalogs.Values)
        {
            if (catalog.Request(node) is { } template) { return new("http", Node.Id, template.Render()); }
        }
        throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
    }
}
