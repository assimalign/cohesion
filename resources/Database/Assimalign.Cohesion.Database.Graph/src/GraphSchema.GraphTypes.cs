using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Internal;

namespace Assimalign.Cohesion.Database.Graph;

public sealed partial class GraphSchema
{
    /// <summary>Reads the current graph type using the session's snapshot.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The immutable element declarations, or null when no type is set.</returns>
    /// <exception cref="DatabaseException">The session is unavailable or its transaction refuses statements.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The read was canceled.</exception>
    public ValueTask<GraphType?> GetGraphTypeAsync(CancellationToken cancellationToken = default)
        => _database.RunAsync(_session, op => new ValueTask<GraphType?>(_database.Catalog.GetGraphType(op.Context.Snapshot) is { } type ? GraphType.FromDeclaration(type) : null), cancellationToken);

    /// <summary>
    /// Atomically replaces the current declarations after validating existing data. Preserves the mode of an existing type.
    /// </summary>
    /// <param name="type">The complete replacement, including any edge declarations.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after commit.</returns>
    /// <exception cref="ArgumentNullException">The type is null.</exception>
    /// <exception cref="DatabaseException">An element is oversized (CG02009), references are invalid (CG03011), rules conflict (CG03009), existing data violates the type (CG03010), a budget is exhausted (CG05004/CG05020), or DDL is in an explicit transaction (CG04025).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale (CG04007).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="DatabaseObjectLockedException">A new, changed or removed rule references a schema-owned definition.</exception>
    public ValueTask SetGraphTypeAsync(GraphType type, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(type);
        return ChangeGraphTypeAsync((_, _) => type, cancellationToken, type);
    }

    /// <summary>
    /// Adds new element types, preserving existing declarations and the current mode.
    /// </summary>
    /// <param name="additions">New element types; existing identifying names are refused.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after validation and commit.</returns>
    /// <exception cref="ArgumentNullException">The additions are null.</exception>
    /// <exception cref="DatabaseException">An element is oversized (CG02009), a rule conflicts (CG03009), an element already exists or a reference is absent (CG03011); validation, budgets, session state or explicit-transaction policy refuses the operation.</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale.</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="DatabaseObjectLockedException">A new, changed or removed rule references a schema-owned definition.</exception>
    public ValueTask AddGraphTypeAsync(GraphType additions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(additions);
        return ChangeGraphTypeAsync((previous, _) => MergeGraphTypes(previous, additions, alter: false), cancellationToken, additions);
    }

    /// <summary>
    /// Replaces the complete declarations of existing element types, preserving unmentioned types and the current mode.
    /// </summary>
    /// <param name="alterations">Replacement declarations; every identifying name must already exist.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after validation and commit.</returns>
    /// <exception cref="ArgumentNullException">The alterations are null.</exception>
    /// <exception cref="DatabaseException">An element is oversized (CG02009), a rule conflicts (CG03009), an element or reference is absent (CG03011); validation, budgets, session state or explicit-transaction policy refuses the operation.</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale.</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="DatabaseObjectLockedException">A new, changed or removed rule references a schema-owned definition.</exception>
    public ValueTask AlterGraphTypeAsync(GraphType alterations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alterations);
        return ChangeGraphTypeAsync((previous, _) => MergeGraphTypes(previous, alterations, alter: true), cancellationToken, alterations);
    }

    /// <summary>
    /// Removes the current type, its mode and its rules, retaining tokens and independent schema constraints.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after commit; dropping an absent type succeeds.</returns>
    /// <exception cref="DatabaseException">Session state, budgets or explicit-transaction policy refuses the operation.</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale.</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="DatabaseObjectLockedException">A removed rule references a schema-owned definition.</exception>
    public ValueTask DropGraphTypeAsync(CancellationToken cancellationToken = default)
        => ChangeGraphTypeAsync((_, _) => null, cancellationToken);

    /// <summary>Removes selected element types; referenced node types require dropping their edges in the same operation.</summary>
    /// <param name="nodeTypes">Identifying labels of node types to remove.</param>
    /// <param name="edgeTypes">Relationship types of edge types to remove.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after commit. Removing the last elements leaves an empty type with its current mode. Empty name lists preserve the current state.</returns>
    /// <exception cref="ArgumentException">A collection is null or contains a blank or repeated name.</exception>
    /// <exception cref="DatabaseException">An element is absent or an edge would have a dangling reference (CG03011); validation, budgets, session state or explicit-transaction policy refuses the operation.</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale.</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    /// <exception cref="DatabaseObjectLockedException">A removed rule references a schema-owned definition.</exception>
    public ValueTask DropGraphTypeAsync(IReadOnlyList<string> nodeTypes, IReadOnlyList<string> edgeTypes,
        CancellationToken cancellationToken = default)
    {
        var nodes = CopyNames(nodeTypes, nameof(nodeTypes));
        var edges = CopyNames(edgeTypes, nameof(edgeTypes));
        return ChangeGraphTypeAsync((previous, budget) =>
        {
            if (nodes.Count == 0 && edges.Count == 0) { return previous; }
            var existingNodes = (previous?.NodeTypes ?? []).ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
            var existingEdges = (previous?.EdgeTypes ?? []).ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
            foreach (string node in nodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.Consume();
                if (!existingNodes.Remove(node)) { throw InvalidGraphTypeChange("DROP", node); }
            }
            foreach (string edge in edges)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.Consume();
                if (!existingEdges.Remove(edge)) { throw InvalidGraphTypeChange("DROP", edge); }
            }
            return GraphType.Create(existingNodes.Values, existingEdges.Values);
        }, cancellationToken);
    }

    private void RefuseGraphTypeUse(GraphOperation op, string name, bool relationship, GraphMemoryOwner memory)
        => _database.Catalog.RefuseGraphTypeUse(name, relationship, op.Context.Snapshot, op.QueryBudget!.Consume, memory.Add);

    private static HashSet<string> CopyNames(IReadOnlyList<string> names, string paramName)
    {
        ArgumentNullException.ThrowIfNull(names, paramName);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in names)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name, paramName);
            if (!result.Add(name)) { throw new ArgumentException(ErrorMessages.GraphTypeDuplicate, paramName); }
        }
        return result;
    }

    private static GraphType? MergeGraphTypes(GraphType? previous, GraphType changes, bool alter)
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
        return GraphType.Create(nodes.Values, edges.Values);
    }

    private static DatabaseException InvalidGraphTypeChange(string operation, string name)
    {
        // A missing DROP name is caller input, with no catalog-record bound. Keep diagnostics
        // bounded and preserve a surrogate pair at the truncation boundary.
        int length = Math.Min(name.Length, 256);
        if (length < name.Length && char.IsHighSurrogate(name[length - 1]) && char.IsLowSurrogate(name[length])) { length--; }
        return DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.GraphTypeChangeInvalid, operation, name[..length]));
    }

    private ValueTask ChangeGraphTypeAsync(Func<GraphType?, GraphPlanExecutor.ExpansionBudget, GraphType?> change, CancellationToken token, GraphType? input = null)
        => WriteAsync(op => ChangeGraphTypeCoreAsync(op, change, token, input), token);

    private async ValueTask ChangeGraphTypeCoreAsync(GraphOperation op,
        Func<GraphType?, GraphPlanExecutor.ExpansionBudget, GraphType?> change, CancellationToken token, GraphType? input = null, bool? closed = null)
    {
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        op.QueryBudget.Consume();
        memory.Add(512); // Current-type publication and its singleton catalog route.
        // Admit fragment capacity before ADD/ALTER allocate their dictionaries and copied
        // result arrays. Existing declarations are covered by the catalog decode grant.
        if (input is not null)
        {
            foreach (var node in input.NodeTypes)
            {
                token.ThrowIfCancellationRequested();
                op.QueryBudget.Consume();
                memory.Add(512);
                GraphCatalogCodec.GetEncodedSize(new CatalogRecord(nodeType: node.Declaration));
            }
            foreach (var edge in input.EdgeTypes)
            {
                token.ThrowIfCancellationRequested();
                op.QueryBudget.Consume();
                memory.Add(512);
                GraphCatalogCodec.GetEncodedSize(new CatalogRecord(edgeType: edge.Declaration));
            }
        }
        var loaded = _database.Catalog.LoadGraphType(op.Context.Snapshot, memory.Add, out var records);
        var previous = loaded is null ? null : GraphType.FromDeclaration(loaded);
        var type = change(previous, op.QueryBudget);
        if (type is null && closed == true) { throw MissingTypeForClose(); }
        if (ReferenceEquals(type, previous))
        {
            if (loaded is not null && closed is { } mode && mode != loaded.IsClosed)
            {
                await PublishGraphTypeModeAsync(op, loaded, records[0], mode, memory, token).ConfigureAwait(false);
            }
            return;
        }
        var declaration = type?.Declaration.WithMode(closed ?? loaded?.IsClosed ?? false);
        var oldNodes = (previous?.NodeTypes ?? []).ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var oldEdges = (previous?.EdgeTypes ?? []).ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        var newNodes = (type?.NodeTypes ?? []).ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var newEdges = (type?.EdgeTypes ?? []).ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        // Removal changes the rules over the old definitions, including removed implied
        // labels. Check both sides of changed declarations, leaving retained ones alone.
        foreach (var node in oldNodes.Values)
        {
            if (!newNodes.TryGetValue(node.IdentifyingLabel, out var next) || !GraphTypeChanges.Same(node.Declaration, next.Declaration))
            { EnsureNodeMutable(node); }
        }
        foreach (var edge in oldEdges.Values)
        {
            if (!newEdges.TryGetValue(edge.RelationshipType, out var next) || !GraphTypeChanges.Same(edge.Declaration, next.Declaration))
            { EnsureMutableDefinition(edge.RelationshipType, true); }
        }
        if (type is not null)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in type.NodeTypes)
            {
                token.ThrowIfCancellationRequested();
                op.QueryBudget.Consume();
                GraphCatalogCodec.GetEncodedSize(new CatalogRecord(nodeType: node.Declaration));
                memory.Add(512L + node.IdentifyingLabel.Length * 2L + node.ImpliedLabels.Sum(label => 48L + label.Length * 2L)
                    + node.Properties.Sum(property => 128L + property.Name.Length * 2L));
                names.Add(node.IdentifyingLabel);
            }
            foreach (var edge in type.EdgeTypes)
            {
                token.ThrowIfCancellationRequested();
                op.QueryBudget.Consume();
                GraphCatalogCodec.GetEncodedSize(new CatalogRecord(edgeType: edge.Declaration));
                memory.Add(512L + (edge.RelationshipType.Length + edge.SourceNodeType.Length + edge.TargetNodeType.Length) * 2L
                    + edge.Properties.Sum(property => 128L + property.Name.Length * 2L));
                if (!names.Contains(edge.SourceNodeType) || !names.Contains(edge.TargetNodeType))
                { throw DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GraphTypeReferenceMissing, edge.RelationshipType)); }
            }
            foreach (var node in type.NodeTypes)
            {
                foreach (string implied in node.ImpliedLabels)
                {
                    op.QueryBudget.Consume();
                    if (names.Contains(implied))
                    { throw DatabaseException.CreateGraphFailure("CG03011", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GraphTypeLabelOverlap, implied)); }
                }
                if (oldNodes.TryGetValue(node.IdentifyingLabel, out var old) && GraphTypeChanges.Same(old.Declaration, node.Declaration)) { continue; }
                EnsureNodeMutable(node);
                _database.Catalog.EnsureNodeTypeCompatible(node.Declaration, op.Context.Snapshot, op.QueryBudget.Consume, memory.Add);
            }
            foreach (var edge in type.EdgeTypes)
            {
                if (oldEdges.TryGetValue(edge.RelationshipType, out var old) && GraphTypeChanges.Same(old.Declaration, edge.Declaration)) { continue; }
                EnsureMutableDefinition(edge.RelationshipType, true);
                _database.Catalog.EnsureEdgeTypeCompatible(edge.Declaration, op.Context.Snapshot, op.QueryBudget.Consume, memory.Add);
            }
            _database.Catalog.ProposeNumbers(op.Context, loaded, declaration);
            if (declaration!.IsClosed && (loaded?.IsClosed != true || RemovesClosedRule(oldNodes, newNodes, oldEdges, newEdges, op.QueryBudget, token)))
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
                if (_database.Catalog.FindLabel(node.IdentifyingLabel, op.Context.Snapshot) is null) { memory.Add(1024); }
                await EnsureDefinitionAsync(op, node.IdentifyingLabel, false, token).ConfigureAwait(false);
                _database.Catalog.AfterGraphTypeMutation?.Invoke("label:" + node.IdentifyingLabel);
                foreach (string label in node.ImpliedLabels)
                {
                    op.QueryBudget.Consume();
                    if (_database.Catalog.FindLabel(label, op.Context.Snapshot) is null) { memory.Add(1024); }
                    await EnsureDefinitionAsync(op, label, false, token).ConfigureAwait(false);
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
                if (_database.Catalog.FindRelationshipType(edge.RelationshipType, op.Context.Snapshot) is null) { memory.Add(1024); }
                await EnsureDefinitionAsync(op, edge.RelationshipType, true, token).ConfigureAwait(false);
                _database.Catalog.AfterGraphTypeMutation?.Invoke("type:" + edge.RelationshipType);
                foreach (var property in edge.Properties)
                {
                    op.QueryBudget.Consume();
                    await _database.Catalog.DiscoverPropertyKeyAsync(property.Name, op.Context, token, memory.Add).ConfigureAwait(false);
                    _database.Catalog.AfterGraphTypeMutation?.Invoke("property:" + property.Name);
                }
            }
        }
        else { _database.Catalog.ProposeNumbers(op.Context, loaded, null); }
        op.AssertGraphTypePublication();
        if (declaration?.IsClosed == true)
        {
            ReserveClosedRoutes(memory, declaration);
            await _database.Catalog.SetGraphTypeAsync(declaration, records, op.Context, token, op.QueryBudget.Consume, memory.Add).ConfigureAwait(false);
        }
        else
        {
            await _database.Catalog.SetGraphTypeAsync(declaration, records, op.Context, token).ConfigureAwait(false);
        }

        void EnsureNodeMutable(GraphNodeType node)
        {
            EnsureMutableDefinition(node.IdentifyingLabel, false);
            foreach (string implied in node.ImpliedLabels) { EnsureMutableDefinition(implied, false); }
        }
        void EnsureMutableDefinition(string name, bool relationship)
        {
            token.ThrowIfCancellationRequested();
            op.QueryBudget.Consume();
            _database.Catalog.EnsureGraphTypeDefinitionMutable(name, relationship, op.Context.Snapshot);
        }
    }

    private void ValidateStrengthenedMembers(GraphOperation op, GraphType type, Dictionary<string, GraphNodeType> oldNodes,
        Dictionary<string, GraphEdgeType> oldEdges, CancellationToken token)
    {
        var budget = op.QueryBudget!;
        var latest = _database.LatestSnapshot(op.Context);
        foreach (var nodeType in type.NodeTypes)
        {
            if (!GraphTypeChanges.RequiresValidation(oldNodes.GetValueOrDefault(nodeType.IdentifyingLabel)?.Declaration, nodeType.Declaration)) { continue; }
            using var cursorMemory = new GraphMemoryOwner(budget.Memory);
            foreach (var node in _database.Store.StreamLabels([nodeType.IdentifyingLabel], latest, token, budget.Consume, cursorMemory.Add))
            {
                using var nodeMemory = new GraphMemoryOwner(budget.Memory);
                nodeMemory.RetainValue(GraphDatabase.Materialize(node), token);
                try
                {
                    var assigned = op.Updates.AssignExisting(node, token);
                    GraphDatabase.ValidateNodeType(nodeType.Declaration, node.Labels, assigned, false, existingData: true);
                }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw ExistingViolation(ErrorMessages.ClosedGraphTypeExistingNode, node.Id, error); }
            }
        }
        foreach (var edgeType in type.EdgeTypes)
        {
            if (!GraphTypeChanges.RequiresValidation(oldEdges.GetValueOrDefault(edgeType.RelationshipType)?.Declaration, edgeType.Declaration)) { continue; }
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
                    GraphDatabase.ValidateEdgeType(edgeType.Declaration, source?.Labels ?? [], target?.Labels ?? [], assigned, false, true);
                }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw ExistingViolation(ErrorMessages.ClosedGraphTypeExistingEdge, edge.Id, error); }
            }
        }
    }
}
