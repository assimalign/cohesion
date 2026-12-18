using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class DatabaseWorkspace
{
    private static readonly string[] _graphSystemLabels =
        ["Labels", "Relationship types", "Property keys", "Indexes", "Constraints", "Current graph type", "Object ownership"];

    private async ValueTask<IReadOnlyList<ToolNode>> GetGraphChildrenAsync(CancellationToken cancellationToken = default)
    {
        var graph = await _catalog.GetGraphAsync(cancellationToken).ConfigureAwait(false);
        var children = new List<ToolNode>();
        if (graph.Type is { } type)
        {
            ToolNodeId graphType = $"{_database.Id}/graph-type";
            _catalogChildren[graphType] = [];
            children.Add(new ToolNode(graphType, "Graph type", "type", false, "graph-type", [],
                Properties: Properties(("Mode", type.Mode), ("Definition", type.Definition))));
        }

        ToolNodeId labels = $"{_database.Id}/labels";
        ToolNodeId relationships = $"{_database.Id}/relationships";
        ToolNodeId indexes = $"{_database.Id}/indexes";
        ToolNodeId constraints = $"{_database.Id}/constraints";
        children.AddRange(
        [
            CatalogFolder(labels, "Labels", "labels", [.. graph.Labels.Select(label => GraphDefinitionNode(labels, label, false))]),
            CatalogFolder(relationships, "Relationship types", "relationships",
                [.. graph.RelationshipTypes.Select(relationship => GraphDefinitionNode(relationships, relationship, true))]),
            CatalogFolder(indexes, "Indexes", "indexes", [.. graph.Indexes.Select(index => GraphIndexNode(indexes, index))]),
            CatalogFolder(constraints, "Constraints", "constraints", [.. graph.Constraints.Select(constraint =>
                new ToolNode($"{constraints}/{Uri.EscapeDataString(constraint.Name)}", constraint.Name, "constraint", false, "constraint", [],
                    $"{constraint.DefinitionName} ({constraint.Property})", Properties(("Database name", constraint.Database),
                        ("Definition type", constraint.DefinitionType), ("Definition ID", constraint.DefinitionId.ToString()),
                        ("Definition name", constraint.DefinitionName), ("Constraint name", constraint.Name), ("Property key", constraint.Property),
                        ("Data type", constraint.DataType ?? "Untyped"), ("Required", YesNo(constraint.Required)))))]),
        ]);
        return children;
    }

    private static ToolNode GraphIndexNode(ToolNodeId folder, GraphIndexMetadata index)
    {
        string kind = DisplayIndexKind(index.Kind);
        string owners = string.Join(", ", index.Owners.Select(owner => owner.Name));
        string keys = string.Join(", ", index.PropertyKeys);
        string summary = $"{owners} ({keys})" + (index.Kind == "EXACT" ? "" : $", {kind}");
        return new ToolNode($"{folder}/{Uri.EscapeDataString(index.Name)}", index.Name, "index", false, "index", [], summary,
            Properties(("Database name", index.Database), ("Index name", index.Name), ("Kind", kind),
                ("Element", index.ElementKind.ToLowerInvariant()),
                (index.ElementKind == "RELATIONSHIP" ? "Relationship types" : "Labels", owners),
                ("Owner IDs", string.Join(", ", index.Owners.Select(owner => owner.Id))),
                ("Property keys", keys), ("Unique", YesNo(index.Unique)),
                ("Analyzer", index.Kind is "FULLTEXT" or "TEXT" ? index.Analyzer : null),
                ("Dimension", Number(index.Dimension)), ("Similarity", index.Similarity)));
    }

    private IReadOnlyList<ToolNode> GetGraphSystemChildren(ToolNodeId folder)
    {
        var action = new ToolAction("database.query.run", "Run", "system", true);
        return [.. _graphSystemLabels.Select(label =>
        {
            ToolNodeId id = $"{folder}/{label.Replace(' ', '-').ToLowerInvariant()}";
            string statement = "SHOW " + label.ToUpperInvariant();
            _previews[id] = new(action.Id, statement, PreviewMode.QueryAndResults);
            return new ToolNode(id, label, "system", false, "query", [action], Properties: Properties(("Statement", statement)));
        })];
    }

    private ToolNode GraphDefinitionNode(ToolNodeId folder, GraphDefinitionMetadata definition, bool relationship)
    {
        ToolNodeId id = $"{folder}/{Uri.EscapeDataString(definition.Name)}";
        string icon = relationship ? "relationship" : "label";
        var action = relationship
            ? new ToolAction("database.query.matchRelationships", "Match first 100 relationships", icon, true)
            : new ToolAction("database.query.matchNodes", "Match first 100 nodes", icon, true);
        string name = QueryRunner.QuoteIdentifier(definition.Name);
        _previews[id] = new(action.Id, relationship
            ? $"MATCH ()-[r:{name}]->() RETURN r LIMIT 100;"
            : $"MATCH (n:{name}) RETURN n LIMIT 100;");
        _catalogChildren[id] = [.. definition.Properties.Select(property =>
        {
            ToolNodeId key = $"{id}/{Uri.EscapeDataString(property.Name)}";
            _catalogChildren[key] = [];
            string dataType = property.DataType ?? "Untyped";
            return new ToolNode(key, property.Name, "column", false, "property", [],
                dataType.ToLowerInvariant() + (property.Required ? ", required" : ""),
                Properties(("Data type", dataType), ("Required", YesNo(property.Required))));
        })];
        return new ToolNode(id, definition.Name, icon, definition.Properties.Count != 0, icon, [action],
            Number(definition.Properties.Count), Properties(("Database name", definition.Database), ("ID", definition.Id.ToString())));
    }
}
