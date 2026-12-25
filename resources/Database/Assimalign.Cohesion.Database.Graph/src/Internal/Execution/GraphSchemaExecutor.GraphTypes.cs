using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphSchemaExecutor
{
    private async ValueTask ExecuteGraphTypeAsync(GraphOperation op, GqlGraphTypeCommand graphType,
        Assimalign.Cohesion.Database.Language.Location? location, CancellationToken token)
    {
        if (graphType.Operation is GqlGraphTypeOperation.Close or GqlGraphTypeOperation.Open)
        {
            await ChangeGraphTypeModeAsync(op, graphType.Operation == GqlGraphTypeOperation.Close, token).ConfigureAwait(false);
            return;
        }
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        // Admit lowering buffers before constructing immutable declarations or mutation maps.
        foreach (var node in graphType.Nodes)
        {
            token.ThrowIfCancellationRequested(); op.QueryBudget.Consume();
            if (node is null || node.Label is null || node.ImpliedLabels is null || node.Properties is null)
            { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
            memory.Add(512L + node.Label.Length * 2L);
            foreach (string label in node.ImpliedLabels)
            {
                op.QueryBudget.Consume();
                if (label is null) { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
                memory.Add(64L + label.Length * 2L);
            }
            foreach (var property in node.Properties) { AdmitProperty(property); }
        }
        foreach (var edge in graphType.Edges)
        {
            token.ThrowIfCancellationRequested(); op.QueryBudget.Consume();
            if (edge is null || edge.Type is null || edge.Source is null || edge.Target is null || edge.Properties is null
                || !ValidEndpoint(edge.SourceKind, edge.Source) || !ValidEndpoint(edge.TargetKind, edge.Target))
            { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
            memory.Add(512L + (edge.Type.Length + edge.Source.Length + edge.Target.Length) * 2L);
            foreach (var property in edge.Properties) { AdmitProperty(property); }
        }
        void AdmitProperty(GqlGraphPropertyType property)
        {
            token.ThrowIfCancellationRequested(); op.QueryBudget.Consume();
            if (property is null || property.Name is null || !Enum.IsDefined(property.Type))
            { throw new GraphPlanningException("CG05001", ErrorMessages.SchemaStandaloneRequired, location); }
            memory.Add(256L + property.Name.Length * 2L);
        }
        static bool ValidEndpoint(GqlGraphEndpointKind kind, string label) => kind switch
        {
            GqlGraphEndpointKind.Any => label.Length == 0,
            GqlGraphEndpointKind.Label or GqlGraphEndpointKind.NodeType => label.Length != 0,
            _ => false,
        };
        if (graphType.Operation == GqlGraphTypeOperation.Drop)
        {
            var nodes = graphType.Nodes.Select(node => node.Label).ToHashSet(StringComparer.Ordinal);
            var edges = graphType.Edges.Select(edge => edge.Type).ToHashSet(StringComparer.Ordinal);
            await ChangeGraphTypeAsync(op, (previous, budget) =>
            {
                if (nodes.Count == 0 && edges.Count == 0) { return previous; }
                var remainingNodes = (previous?.NodeTypes ?? []).ToDictionary(node => node.IdentifyingLabel, StringComparer.Ordinal);
                var remainingEdges = (previous?.EdgeTypes ?? []).ToDictionary(edge => edge.RelationshipType, StringComparer.Ordinal);
                foreach (string name in nodes) { budget.Consume(); if (!remainingNodes.Remove(name)) { throw InvalidGraphTypeChange("DROP", name); } }
                foreach (string name in edges) { budget.Consume(); if (!remainingEdges.Remove(name)) { throw InvalidGraphTypeChange("DROP", name); } }
                // A label endpoint that names a node type is a reference to it, whatever form declared it.
                foreach (var edge in remainingEdges.Values.OrderBy(edge => edge.RelationshipType, StringComparer.Ordinal))
                {
                    budget.Consume();
                    string? named = nodes.Contains(edge.SourceLabel) ? edge.SourceLabel : nodes.Contains(edge.TargetLabel) ? edge.TargetLabel : null;
                    if (named is not null)
                    {
                        throw DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture,
                            ErrorMessages.GraphTypeDropReferenced, named, edge.RelationshipType));
                    }
                }
                return GraphTypeDeclaration.Create(remainingNodes.Values, remainingEdges.Values);
            }, token, closed: graphType.IsClosed).ConfigureAwait(false);
        }
        else
        {
            GraphTypeDeclaration type;
            try
            {
                type = GraphTypeDeclaration.Create(graphType.Nodes.Select(node => GraphNodeTypeDeclaration.Create(node.Label, node.ImpliedLabels,
                        node.Properties.Select(property => GraphPropertyTypeDeclaration.Create(property.Name, StorageType(property.Type), property.Required)))),
                    graphType.Edges.Select(edge => GraphEdgeTypeDeclaration.Create(edge.Type, edge.Source, edge.Target,
                        edge.Properties.Select(property => GraphPropertyTypeDeclaration.Create(property.Name, StorageType(property.Type), property.Required)))));
            }
            catch (ArgumentException)
            { throw DatabaseException.CreateGraphFailure("CG03011", ErrorMessages.GraphTypeDuplicate); }
            // A variable or a label with the marker asks for a node type of the resulting type. The
            // catalog keeps only the label, so the request is checked here and not stored.
            var nodeTypeEndpoints = new List<(string Edge, string Label)>();
            foreach (var edge in graphType.Edges.OrderBy(edge => edge.Type, StringComparer.Ordinal))
            {
                if (edge.SourceKind == GqlGraphEndpointKind.NodeType) { nodeTypeEndpoints.Add((edge.Type, edge.Source)); }
                if (edge.TargetKind == GqlGraphEndpointKind.NodeType) { nodeTypeEndpoints.Add((edge.Type, edge.Target)); }
            }
            await ChangeGraphTypeAsync(op, (previous, _) => graphType.Operation == GqlGraphTypeOperation.Set ? type :
                MergeGraphTypes(previous, type, graphType.Operation == GqlGraphTypeOperation.Alter), token, type, graphType.IsClosed,
                alter: graphType.Operation == GqlGraphTypeOperation.Alter, nodeTypeEndpoints).ConfigureAwait(false);
        }
    }

    private static GraphTypeDeclaration? MergeGraphTypes(GraphTypeDeclaration? previous, GraphTypeDeclaration changes, bool alter)
    {
        if (changes.NodeTypes.Count == 0 && changes.EdgeTypes.Count == 0) { return previous; }
        var nodes = (previous?.NodeTypes ?? []).ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var edges = (previous?.EdgeTypes ?? []).ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        foreach (var node in changes.NodeTypes)
        {
            if (nodes.ContainsKey(node.IdentifyingLabel) != alter) { throw InvalidGraphTypeChange(alter ? "ALTER" : "ADD", node.IdentifyingLabel); }
            nodes[node.IdentifyingLabel] = node;
        }
        foreach (var edge in changes.EdgeTypes)
        {
            if (edges.ContainsKey(edge.RelationshipType) != alter) { throw InvalidGraphTypeChange(alter ? "ALTER" : "ADD", edge.RelationshipType); }
            edges[edge.RelationshipType] = edge;
        }
        return GraphTypeDeclaration.Create(nodes.Values, edges.Values);
    }

    private static DatabaseException InvalidGraphTypeChange(string operation, string name)
    {
        return DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.GraphTypeChangeInvalid, operation, Bounded(name)));
    }

    // A name from the statement is caller input, with no catalog-record bound. Keep diagnostics
    // bounded and preserve a surrogate pair at the truncation boundary.
    private static string Bounded(string name)
    {
        int length = Math.Min(name.Length, 256);
        if (length < name.Length && char.IsHighSurrogate(name[length - 1]) && char.IsLowSurrogate(name[length])) { length--; }
        return name[..length];
    }

    private async ValueTask ChangeGraphTypeAsync(GraphOperation op,
        Func<GraphTypeDeclaration?, GraphPlanExecutor.ExpansionBudget, GraphTypeDeclaration?> change, CancellationToken token, GraphTypeDeclaration? input = null, bool? closed = null, bool alter = false,
        IReadOnlyList<(string Edge, string Label)>? nodeTypeEndpoints = null)
    {
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        op.QueryBudget.Consume();
        memory.Add(512); // Current-type publication and its singleton catalog route.
        // Check the incoming records once. Retained members already fit their catalog slots.
        if (input is not null)
        {
            foreach (var node in input.NodeTypes)
            {
                token.ThrowIfCancellationRequested();
                GraphCatalogCodec.GetEncodedSize(new CatalogRecord(nodeType: node));
            }
            foreach (var edge in input.EdgeTypes)
            {
                token.ThrowIfCancellationRequested();
                GraphCatalogCodec.GetEncodedSize(new CatalogRecord(edgeType: edge));
            }
        }
        var previous = _database.Catalog.LoadGraphType(op.Context.Snapshot, memory.Add, out var records);
        var type = change(previous, op.QueryBudget);
        if (type is null && closed == true) { throw MissingTypeForClose(); }
        if (ReferenceEquals(type, previous))
        {
            if (previous is not null && closed is { } mode && mode != previous.IsClosed)
            {
                await PublishGraphTypeModeAsync(op, previous, records[0], mode, memory, token).ConfigureAwait(false);
            }
            return;
        }
        var declaration = type!.WithMode(closed ?? previous?.IsClosed ?? false);
        var oldNodes = (previous?.NodeTypes ?? []).ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var oldEdges = (previous?.EdgeTypes ?? []).ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        var newNodes = type.NodeTypes.ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var newEdges = type.EdgeTypes.ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        op.AssertGraphTypePublication();
        var publication = _database.Catalog.PrepareGraphTypeChange(declaration, records, _session.Actor, alter);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in type.NodeTypes)
        {
            token.ThrowIfCancellationRequested();
            op.QueryBudget.Consume();
            memory.Add(512L + node.IdentifyingLabel.Length * 2L + node.ImpliedLabels.Sum(label => 48L + label.Length * 2L)
                + node.Properties.Sum(property => 128L + property.Name.Length * 2L));
            names.Add(node.IdentifyingLabel);
        }
        foreach (var edge in type.EdgeTypes)
        {
            token.ThrowIfCancellationRequested();
            op.QueryBudget.Consume();
            memory.Add(512L + (edge.RelationshipType.Length + edge.SourceLabel.Length + edge.TargetLabel.Length) * 2L
                + edge.Properties.Sum(property => 128L + property.Name.Length * 2L));
        }
        foreach (var (edge, label) in nodeTypeEndpoints ?? [])
        {
            op.QueryBudget.Consume();
            if (!names.Contains(label))
            {
                throw DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.GraphTypeReferenceMissing, Bounded(edge), Bounded(label)));
            }
        }
        foreach (var node in type.NodeTypes)
        {
            foreach (string implied in node.ImpliedLabels)
            {
                op.QueryBudget.Consume();
                if (names.Contains(implied))
                { throw DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GraphTypeLabelOverlap, implied)); }
            }
            if (oldNodes.TryGetValue(node.IdentifyingLabel, out var old) && GraphTypeChanges.Same(old, node)) { continue; }
            _database.Catalog.EnsureNodeTypeCompatible(node, op.Context.Snapshot, op.QueryBudget.Consume, memory.Add);
        }
        foreach (var edge in type.EdgeTypes)
        {
            if (oldEdges.TryGetValue(edge.RelationshipType, out var old) && GraphTypeChanges.Same(old, edge)) { continue; }
            _database.Catalog.EnsureEdgeTypeCompatible(edge, op.Context.Snapshot, op.QueryBudget.Consume, memory.Add);
        }
        _database.Catalog.ProposeNumbers(op.Context, previous, declaration);
        if (declaration.IsClosed && (previous?.IsClosed != true || RemovesClosedRule(oldNodes, newNodes, oldEdges, newEdges, op.QueryBudget, token)))
        {
            ValidateClosedGraphType(op, declaration, token);
        }
        else
        {
            ValidateStrengthenedMembers(op, type, oldNodes, oldEdges, token);
        }
        // Discover tokens in the same logical transaction, independently of type enforcement.
        foreach (var node in type.NodeTypes)
        {
            op.QueryBudget.Consume();
            if (_database.Catalog.FindLabel(node.IdentifyingLabel, op.Context.Snapshot) is null)
            {
                memory.Add(1024);
                await SaveDefinitionAsync(op, node.IdentifyingLabel, false, token).ConfigureAwait(false);
            }
            _database.Catalog.AfterGraphTypeMutation?.Invoke("label:" + node.IdentifyingLabel);
            foreach (string label in node.ImpliedLabels)
            {
                op.QueryBudget.Consume();
                if (_database.Catalog.FindLabel(label, op.Context.Snapshot) is null)
                {
                    memory.Add(1024);
                    await SaveDefinitionAsync(op, label, false, token).ConfigureAwait(false);
                }
                _database.Catalog.AfterGraphTypeMutation?.Invoke("label:" + label);
            }
            foreach (var property in node.Properties)
            {
                op.QueryBudget.Consume();
                await _database.Catalog.DiscoverPropertyKeyAsync(property.Name, op.Context, token, memory.Add).ConfigureAwait(false);
                _database.Catalog.AfterGraphTypeMutation?.Invoke("property:" + property.Name);
            }
        }
        foreach (var edge in type.EdgeTypes)
        {
            op.QueryBudget.Consume();
            if (_database.Catalog.FindRelationshipType(edge.RelationshipType, op.Context.Snapshot) is null)
            {
                memory.Add(1024);
                await SaveDefinitionAsync(op, edge.RelationshipType, true, token).ConfigureAwait(false);
            }
            _database.Catalog.AfterGraphTypeMutation?.Invoke("type:" + edge.RelationshipType);
            foreach (var property in edge.Properties)
            {
                op.QueryBudget.Consume();
                await _database.Catalog.DiscoverPropertyKeyAsync(property.Name, op.Context, token, memory.Add).ConfigureAwait(false);
                _database.Catalog.AfterGraphTypeMutation?.Invoke("property:" + property.Name);
            }
        }
        op.AssertGraphTypePublication();
        if (declaration.IsClosed)
        {
            ReserveClosedRoutes(memory, declaration);
            await _database.Catalog.SetGraphTypeAsync(declaration, publication, op.Context, token, op.QueryBudget.Consume, memory.Add).ConfigureAwait(false);
        }
        else
        {
            await _database.Catalog.SetGraphTypeAsync(declaration, publication, op.Context, token).ConfigureAwait(false);
        }
    }

    private void ValidateStrengthenedMembers(GraphOperation op, GraphTypeDeclaration type, Dictionary<string, GraphNodeTypeDeclaration> oldNodes,
        Dictionary<string, GraphEdgeTypeDeclaration> oldEdges, CancellationToken token)
    {
        var budget = op.QueryBudget!;
        var latest = _database.LatestSnapshot(op.Context);
        foreach (var nodeType in type.NodeTypes)
        {
            if (!GraphTypeChanges.RequiresValidation(oldNodes.GetValueOrDefault(nodeType.IdentifyingLabel), nodeType)) { continue; }
            using var cursorMemory = new GraphMemoryOwner(budget.Memory);
            foreach (var node in _database.Store.StreamLabels([nodeType.IdentifyingLabel], latest, token, budget.Consume, cursorMemory.Add))
            {
                using var nodeMemory = new GraphMemoryOwner(budget.Memory);
                nodeMemory.RetainValue(GraphDatabase.Materialize(node), token);
                try
                {
                    var assigned = op.Updates.AssignExisting(node, token);
                    GraphDatabase.ValidateNodeType(nodeType, node.Labels, assigned, false, existingData: true);
                }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw ExistingViolation(ErrorMessages.ClosedGraphTypeExistingNode, node.Id, error); }
            }
        }
        foreach (var edgeType in type.EdgeTypes)
        {
            if (!GraphTypeChanges.RequiresValidation(oldEdges.GetValueOrDefault(edgeType.RelationshipType), edgeType)) { continue; }
            _database.Catalog.BeforeGraphTypeValidation?.Invoke(edgeType.RelationshipType);
            using var cursorMemory = new GraphMemoryOwner(budget.Memory);
            foreach (var edge in _database.Store.StreamRelationshipTypes([edgeType.RelationshipType], latest, token, budget.Consume, cursorMemory.Add))
            {
                using var edgeMemory = new GraphMemoryOwner(budget.Memory);
                edgeMemory.RetainValue(GraphDatabase.Materialize(edge), token);
                budget.Consume();
                var source = _database.Store.FindNode(edge.SourceId, latest);
                var target = edge.SourceId == edge.TargetId ? source : _database.Store.FindNode(edge.TargetId, latest);
                if (source is { } from) { edgeMemory.RetainValue(GraphDatabase.Materialize(from), token); }
                if (target is { } to && edge.SourceId != edge.TargetId) { edgeMemory.RetainValue(GraphDatabase.Materialize(to), token); }
                try
                {
                    var assigned = op.Updates.AssignExisting(edge, token);
                    GraphDatabase.ValidateEdgeType(edgeType, source?.Labels ?? [], target?.Labels ?? [], assigned, false, true);
                }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw ExistingViolation(ErrorMessages.ClosedGraphTypeExistingEdge, edge.Id, error); }
            }
        }
    }
}
