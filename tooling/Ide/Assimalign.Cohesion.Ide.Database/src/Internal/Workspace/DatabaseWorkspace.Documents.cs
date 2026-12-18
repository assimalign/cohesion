using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class DatabaseWorkspace
{
    private readonly Dictionary<ToolNodeId, (string Name, ToolNode Indexes)> _documentCollections = [];
    private readonly Dictionary<ToolNodeId, string> _documentFieldFolders = [];

    private async ValueTask<IReadOnlyList<ToolNode>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        var catalog = await _catalog.GetDocumentsAsync(cancellationToken).ConfigureAwait(false);
        var children = new List<ToolNode>();
        var action = new ToolAction("database.query.select", "Select first 100 documents", "collection", true);
        foreach (var collection in catalog.Collections)
        {
            string name = collection.Name;
            ToolNodeId id = $"{_database.Id}/collections/{Uri.EscapeDataString(name)}";
            _previews[id] = new(action.Id, $"SELECT * FROM {QueryRunner.QuoteIdentifier(name)} LIMIT 100;");
            ToolNodeId indexes = $"{id}/indexes";
            var folder = CatalogFolder(indexes, "Indexes", "indexes",
                [.. collection.Indexes.Select(index => DocumentIndexNode(indexes, index))]);
            _documentCollections[id] = (name, folder);
            _documentFieldFolders[$"{id}/fields"] = name;
            var properties = Properties(("Catalog", collection.Catalog), ("Owner", collection.Owner),
                ("Owning schema", collection.OwningSchema ?? "None"), ("Indexes", Number(collection.IndexCount)));
            children.Add(new ToolNode(id, name, "collection", true, "collection", [action], Properties: properties));
        }

        return children;
    }

    private static ToolNode DocumentIndexNode(ToolNodeId folder, DocumentIndexMetadata index)
    {
        string kind = DisplayIndexKind(index.Kind);
        string summary = $"({index.Paths})" + (index.Kind == "BTREE" ? "" : $", {kind}") + (index.Unique ? ", unique" : "");
        return new ToolNode($"{folder}/{Uri.EscapeDataString(index.Name)}", index.Name, "index", false, "index", [], summary,
            Properties(("Index name", index.Name), ("Kind", kind), ("Paths", index.Paths),
                ("Unique", YesNo(index.Unique)), ("Include missing", YesNo(index.IncludeMissing)),
                ("Analyzer", index.Analyzer), ("Dimension", Number(index.Dimension)), ("Similarity", index.Similarity),
                ("Min", index.Min?.ToString(CultureInfo.InvariantCulture)), ("Max", index.Max?.ToString(CultureInfo.InvariantCulture)),
                ("Bits", Number(index.Bits))));
    }

    private IReadOnlyList<ToolNode> GetDocumentSystemChildren(ToolNodeId folder)
    {
        _catalog.LoadSystemTypes();
        var action = new ToolAction("database.query.select", "Select first 100 documents", "collection", true);
        string first = (_catalog.FirstCollection ?? "").Replace("'", "''", StringComparison.Ordinal);
        return [.. DocumentsCatalogReader.SystemCollections.Select(collection =>
        {
            string name = $"{DocumentsCatalogReader.SystemSchema}.{collection.Name}";
            ToolNodeId id = $"{folder}/{name}";
            bool samples = collection.Name == DocumentsCatalogReader.Fields;
            string filter = samples ? $" WHERE COLLECTION_NAME = '{first}'" : "";
            _previews[id] = new(action.Id, $"SELECT * FROM {name}{filter} LIMIT 100;",
                samples ? PreviewMode.QueryOnly : PreviewMode.Results);
            return new ToolNode(id, name, "collection", false, "collection", [action],
                Properties: Properties(("Description", collection.Description)));
        })];
    }

    private (ToolNodeId Folder, string Collection, string? Path)? FindDocumentFieldNode(ToolNodeId node)
    {
        if (_documentFieldFolders.TryGetValue(node, out var collection))
        {
            return (node, collection, null);
        }
        string id = node.Value;
        int slash = id.LastIndexOf('/');
        if (slash > 0 && slash < id.Length - 1)
        {
            ToolNodeId folder = id[..slash];
            if (_documentFieldFolders.TryGetValue(folder, out collection))
            {
                return (folder, collection, Uri.UnescapeDataString(id[(slash + 1)..]));
            }
        }
        return null;
    }

    private async ValueTask<TreeBranch> GetDocumentFieldBranchAsync(ToolNodeId folder, string collection, string? path,
        CancellationToken cancellationToken = default)
    {
        var fields = await _catalog.GetDocumentFieldsAsync(collection, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ToolNode> children = [.. fields.ChildrenOf(path).Select(field => FieldNode(folder, field, fields))];
        return new(children, path is null ? FieldsFolder(folder, fields) : null);
    }

    private static ToolNode FieldsFolder(ToolNodeId folder, DocumentFieldSample? fields)
    {
        IReadOnlyList<ToolProperty>? properties = null;
        if (fields is { SampledDocuments: int sampled, SampleComplete: bool complete, PathListComplete: bool pathsComplete })
        {
            var notes = new List<string>();
            if (!complete)
            {
                notes.Add($"Sampled from the first {sampled.ToString("N0", CultureInfo.InvariantCulture)} documents.");
            }
            if (!pathsComplete)
            {
                notes.Add("The sample reached the 4,096 path-and-type limit.");
            }
            properties = Properties(("Sampled documents", Number(sampled)), ("All documents sampled", YesNo(complete)),
                ("All paths listed", YesNo(pathsComplete)), ("Note", notes.Count == 0 ? null : string.Join(" ", notes)));
        }
        else if (fields is not null)
        {
            properties = Properties(("Note", "The sample returned no field paths."));
        }
        return new(folder, "Fields", "folder", true, "fields", [], Number(fields?.ChildrenOf(null).Length), properties, ReloadOnExpand: true);
    }

    private static ToolNode FieldNode(ToolNodeId folder, DocumentFieldMetadata field, DocumentFieldSample sample)
    {
        string description = field.DataTypes;
        if (field.Documents is int documents && sample.SampledDocuments is int sampled && documents < sampled)
        {
            description += string.Create(CultureInfo.InvariantCulture, $", {documents:N0} of {sampled:N0}");
        }
        string counts = Number(field.Documents) ?? string.Join(", ", field.Kinds.Select(kind => $"{kind.Type}: {Number(kind.Documents)}"));
        return new ToolNode($"{folder}/{Uri.EscapeDataString(field.Path)}", field.Label, "column", sample.ChildrenOf(field.Path).Length != 0,
            "field", [], description, Properties(("Path", field.Path), ("Data types", field.DataTypes), ("Documents", counts),
                ("Sampled documents", Number(sample.SampledDocuments))));
    }
}
