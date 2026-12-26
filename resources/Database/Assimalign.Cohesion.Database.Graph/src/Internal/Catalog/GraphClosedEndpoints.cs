using System;
using System.Collections.Generic;
using System.Diagnostics;


namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// Endpoint declarations selected by a removed label, built before a closed type becomes visible.
/// </summary>
[DebuggerDisplay("Edge types = {EdgeTypeCount}, endpoint labels = {EndpointLabelCount}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class GraphClosedEndpoints
{
    private readonly Dictionary<string, List<(GraphEdgeTypeDeclaration Type, GraphIncidentDirection Direction)>> _byLabel = new(StringComparer.Ordinal);

    private readonly Dictionary<string, (Guid Id, GraphEdgeTypeDeclaration Type)> _types = new(StringComparer.Ordinal);

    public int EdgeTypeCount => _types.Count;

    public int EndpointLabelCount => _byLabel.Count;

    internal Guid TypeId(string name) => _types[name].Id;

    internal GraphEdgeTypeDeclaration EdgeType(string name) => _types[name].Type;

    internal IReadOnlyDictionary<string, List<(GraphEdgeTypeDeclaration Type, GraphIncidentDirection Direction)>> ByLabel => _byLabel;

    internal void Add(GraphEdgeTypeDeclaration edge, Guid id)
    {
        _types.Add(edge.RelationshipType, (id, edge));
        // An any-node endpoint has no label, so no label removal can break it.
        AddEndpoint(edge.SourceLabel, GraphIncidentDirection.Outgoing);
        AddEndpoint(edge.TargetLabel, GraphIncidentDirection.Incoming);

        void AddEndpoint(string label, GraphIncidentDirection direction)
        {
            if (label.Length == 0) { return; }
            if (!_byLabel.TryGetValue(label, out var types)) { _byLabel.Add(label, types = []); }
            types.Add((edge, direction));
        }
    }

    private sealed class DebugView
    {
        private readonly GraphClosedEndpoints _target;

        public DebugView(GraphClosedEndpoints value) => _target = value;

        public int EdgeTypeCount => _target.EdgeTypeCount;

        public int EndpointLabelCount => _target.EndpointLabelCount;
    }
}
