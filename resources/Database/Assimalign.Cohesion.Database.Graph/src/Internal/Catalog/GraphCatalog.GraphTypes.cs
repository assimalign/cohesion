using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphCatalog
{
    // The graph type and named scripts share a database-scoped identity, private to kinds 6-9.
    internal static readonly Guid GraphTypeId = new("672bf6e9-3491-4306-a153-2a0f4c0370ed");
    internal Action<string>? AfterGraphTypeMutation { get; set; }
    internal Action<string>? BeforeGraphTypeValidation { get; set; }

    // The writer's statement context shares its transaction's terminal state. Session
    // teardown can end that context while the old C# flow is unwinding. Such a flow must
    // neither consume an active proposal nor overwrite a successor's publication.
    private GraphClosedEndpoints? _closedEndpoints;
    private GraphClosedEndpoints? _proposedEndpoints;
    private TransactionContext? _modeWriter;

    internal GraphClosedEndpoints? ClosedEndpoints
    {
        get
        {
            if (Volatile.Read(ref _modeWriter) is null) { return _closedEndpoints; }
            lock (_sync)
            {
                AdoptCompletedGraphTypeMode();
                return _closedEndpoints;
            }
        }
    }

    private void AdoptCompletedGraphTypeMode()
    {
        if (_modeWriter is null) { return; }
        var state = _modeWriter.State;
        if (state == TransactionState.Active) { return; }
        if (state == TransactionState.Committed) { _closedEndpoints = _proposedEndpoints; }
        _proposedEndpoints = null;
        Volatile.Write(ref _modeWriter, null);
    }

    internal void TrackGraphTypeMode(TransactionContext context, GraphTypeDeclaration type, Action? consume = null, Action<long>? reserve = null)
    {
        GraphClosedEndpoints? proposed = null;
        if (type.IsClosed)
        {
            proposed = new();
            foreach (var edge in type.EdgeTypes)
            {
                consume?.Invoke();
                AddClosedEndpoint(proposed, edge, context.Snapshot, reserve);
            }
        }
        lock (_sync)
        {
            EnsureActive(context);
            AdoptCompletedGraphTypeMode();
            _proposedEndpoints = proposed;
            Volatile.Write(ref _modeWriter, context);
        }
    }

    private void AddClosedEndpoint(GraphClosedEndpoints endpoints, GraphEdgeTypeDeclaration edge, TransactionSnapshot snapshot, Action<long>? reserve = null)
    {
        var token = Find(2, Guid.Empty, edge.RelationshipType, snapshot, reserve);
        if (token is null) { throw new GraphCatalogException("CG06006", ErrorMessages.GraphTypeRecordInvalid); }
        endpoints.Add(edge, token.Value.Record.Id);
    }

    internal void CheckClosedMarker(TransactionSnapshot snapshot, TransactionSnapshot latest, Action<long> reserve)
    {
        var previous = Find(6, Guid.Empty, "CURRENT", snapshot, latest, out var current, reserve);
        if (previous?.Reference != current?.Reference || current?.Record.GraphType?.IsClosed != true) { throw Conflict(); }
    }

    // Per-catalog fault injection for the close validation budget guards.
    internal bool SkipClosedValidationWorkCharge { get; set; }
    internal bool SkipClosedValidationMemoryCharge { get; set; }

    internal Found? GetGraphTypeMarker(TransactionSnapshot snapshot, Action<long>? reserve = null)
        => Find(6, Guid.Empty, "CURRENT", snapshot, reserve);

    internal bool HasGraphTypeMarker()
    {
        lock (_sync) { return _versions.ContainsKey((6, Guid.Empty, "CURRENT")); }
    }

    internal bool HasGraphType(TransactionSnapshot snapshot) => Find(6, Guid.Empty, "CURRENT", snapshot) is not null;

    internal GraphTypeDeclaration? GetGraphType(TransactionSnapshot snapshot, Action<long>? reserve = null)
        => LoadGraphType(snapshot, reserve, out _);

    internal GraphTypeDeclaration? LoadGraphType(TransactionSnapshot snapshot, Action<long>? reserve, out IReadOnlyList<Found> records)
    {
        var marker = GetGraphTypeMarker(snapshot, reserve);
        if (marker is null) { records = []; return null; }
        return LoadGraphType(marker.Value, snapshot, reserve, out records);
    }

    internal GraphTypeDeclaration LoadGraphType(Found marker, TransactionSnapshot snapshot, Action<long>? reserve, out IReadOnlyList<Found> records)
    {
        var nodes = List(7, GraphTypeId, snapshot, reserve);
        var edges = List(8, GraphTypeId, snapshot, reserve);
        records = new[] { marker }.Concat(nodes).Concat(edges).ToArray();
        return GraphTypeDeclaration.Create(nodes.Select(item => item.Record.NodeType!), edges.Select(item => item.Record.EdgeType!)).WithMode(marker.Record.GraphType!.IsClosed);
    }

    internal GraphNodeTypeDeclaration? GetNodeTypeForWrite(string label, TransactionSnapshot snapshot, TransactionSnapshot latest, Action<long>? reserve = null)
    {
        // One physical read/decode per candidate pins the immutable declaration for both
        // visibility decisions and the ensuing validation. No mutable metadata cache.
        var previous = Find(7, GraphTypeId, label, snapshot, latest, out var current, reserve);
        if (previous?.Reference != current?.Reference) { throw Conflict(); }
        return previous?.Record.NodeType;
    }

    internal GraphEdgeTypeDeclaration? GetEdgeTypeForWrite(string type, TransactionSnapshot snapshot, TransactionSnapshot latest, Action<long>? reserve = null)
    {
        var previous = Find(8, GraphTypeId, type, snapshot, latest, out var current, reserve);
        if (previous?.Reference != current?.Reference) { throw Conflict(); }
        return previous?.Record.EdgeType;
    }

    internal IReadOnlyList<GraphEdgeTypeDeclaration> GetEdgeTypesForLabelWrite(TransactionSnapshot latest,
        Action<long> reserve)
        => List(8, GraphTypeId, latest, reserve).Select(item => item.Record.EdgeType!).ToArray();

    private void RefuseOwnedElement(CatalogRecord definition, TransactionSnapshot snapshot, Action? consume, Action<long>? reserve)
    {
        if (definition.RelationshipType is not null)
        {
            consume?.Invoke();
            if (Find(8, GraphTypeId, definition.Name, snapshot, reserve) is { } edge)
            { RequireAuthority(edge.Record, GraphSchemaActor.Session, "CREATE CONSTRAINT"); }
            return;
        }
        // A constraint on an implied label can also exclude nodes the declaration permits.
        foreach (var item in List(7, GraphTypeId, snapshot, reserve))
        {
            consume?.Invoke();
            if (item.Record.Name == definition.Name || item.Record.NodeType!.ImpliedLabels.Contains(definition.Name, StringComparer.Ordinal))
            { RequireAuthority(item.Record, GraphSchemaActor.Session, "CREATE CONSTRAINT"); }
        }
    }

    internal void EnsureNodeTypeCompatible(GraphNodeTypeDeclaration node, TransactionSnapshot snapshot, Action consume, Action<long> reserve)
    {
        if (node.Properties.Count == 0) { return; }
        if (FindLabel(node.IdentifyingLabel, snapshot) is not { } label) { return; }
        EnsureElementTypeCompatible(label.Id, node.Properties, snapshot, consume, reserve);
    }

    internal void EnsureEdgeTypeCompatible(GraphEdgeTypeDeclaration edge, TransactionSnapshot snapshot, Action consume, Action<long> reserve)
    {
        if (edge.Properties.Count == 0 || FindRelationshipType(edge.RelationshipType, snapshot) is not { } type) { return; }
        EnsureElementTypeCompatible(type.Id, edge.Properties, snapshot, consume, reserve);
    }

    private void EnsureElementTypeCompatible(Guid definition, IReadOnlyList<GraphPropertyTypeDeclaration> properties,
        TransactionSnapshot snapshot, Action consume, Action<long> reserve)
    {
        var constraints = List(5, definition, snapshot, reserve);
        foreach (var property in properties)
        {
            foreach (var constraint in constraints)
            {
                consume();
                if (constraint.Record.Constraint is { Type: { } type } rule && rule.PropertyKey == property.Name && type != property.Type)
                { throw ConstraintConflict(property.Name); }
            }
        }
    }

    private void EnsureGraphPropertyCompatible(Guid definition, string property, Types.DatabaseType type, TransactionSnapshot snapshot,
        Action? consume = null, Action<long>? reserve = null)
    {
        var label = FindLabel(definition, snapshot);
        var relationship = label is null ? FindRelationshipType(definition, snapshot) : null;
        var properties = label is { } nodeLabel ? Find(7, GraphTypeId, nodeLabel.Name, snapshot, reserve)?.Record.NodeType?.Properties
            : relationship is { } edgeType ? Find(8, GraphTypeId, edgeType.Name, snapshot, reserve)?.Record.EdgeType?.Properties : null;
        if (properties is null) { return; }
        foreach (var item in properties)
        {
            consume?.Invoke();
            if (item.Name == property && item.Type != type) { throw ConstraintConflict(property); }
        }
    }

    internal void RefuseGraphTypeUse(string name, bool relationship, TransactionSnapshot snapshot, Action consume, Action<long> reserve)
    {
        consume();
        if (Find(relationship ? (byte)8 : (byte)7, GraphTypeId, name, snapshot, reserve) is not null)
        { throw InUse(); }
        if (relationship) { return; }
        foreach (var node in List(7, GraphTypeId, snapshot, reserve))
        {
            consume();
            if (node.Record.NodeType!.ImpliedLabels.Contains(name, StringComparer.Ordinal)) { throw InUse(); }
        }
        GraphCatalogException InUse() => new("CG03003", relationship ? ErrorMessages.RelationshipTypeInUse : ErrorMessages.LabelInUse) { IsCallerError = true };
    }

    internal readonly record struct GraphTypeChange(DatabaseObjectOwner Owner, bool WasClosed, bool NeedsMarker,
        List<Found?> Removed, Dictionary<string, GraphNodeTypeDeclaration> Nodes, Dictionary<string, GraphEdgeTypeDeclaration> Edges,
        HashSet<(byte Kind, string Name)>? Retained)
    {
        internal DatabaseObjectOwner OwnerOf(byte kind, string name)
            => Retained?.Contains((kind, name)) == true ? DatabaseObjectOwner.Schema : Owner;
    }

    // Decide ownership before token discovery can write. The autocommit writer refreshed
    // its read-committed snapshot under the writer lock, so previous is also the latest state.
    internal GraphTypeChange PrepareGraphTypeChange(GraphTypeDeclaration type, IReadOnlyList<Found> previous,
        GraphSchemaActor actor, bool alter)
    {
        bool wasClosed = previous.Count != 0 && previous[0].Record.GraphType!.IsClosed;
        bool closed = type.IsClosed;
        bool needsMarker = previous.Count == 0 || wasClosed != closed;
        var nodes = type.NodeTypes.ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var edges = type.EdgeTypes.ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        var removed = new List<Found?>();
        HashSet<(byte Kind, string Name)>? retained = null;
        foreach (var old in previous)
        {
            bool unchanged = old.Record.Kind switch
            {
                6 => !needsMarker,
                7 => nodes.TryGetValue(old.Record.Name, out var node) && GraphTypeChanges.Same(old.Record.NodeType!, node),
                8 => edges.TryGetValue(old.Record.Name, out var edge) && GraphTypeChanges.Same(old.Record.EdgeType!, edge),
                _ => false,
            };
            // A selective ALTER reuses the very same declaration objects for unlisted
            // members. Only the listed members can transfer without a content change.
            if (unchanged && alter && actor == GraphSchemaActor.Declaration && old.Record.Owner == DatabaseObjectOwner.Adhoc)
            {
                if (old.Record.Kind == 7) { unchanged = ReferenceEquals(old.Record.NodeType, nodes[old.Record.Name]); }
                if (old.Record.Kind == 8) { unchanged = ReferenceEquals(old.Record.EdgeType, edges[old.Record.Name]); }
            }
            if (unchanged)
            {
                if (old.Record.Kind == 7) { nodes.Remove(old.Record.Name); }
                if (old.Record.Kind == 8) { edges.Remove(old.Record.Name); }
            }
            else
            {
                RequireAuthority(old.Record, actor, "ALTER CURRENT GRAPH TYPE");
                // A named script can replace an owned element without taking it out of the declaration.
                if (actor == GraphSchemaActor.Script && old.Record.Owner == DatabaseObjectOwner.Schema)
                {
                    (retained ??= []).Add((old.Record.Kind, old.Record.Name));
                }
                removed.Add(old);
            }
        }
        // A closed marker pins the complete endpoint routing index. Replace it for any
        // change to the closed declarations so each write needs just one epoch check.
        if (closed && !needsMarker && (removed.Count != 0 || nodes.Count != 0 || edges.Count != 0))
        {
            needsMarker = true;
            removed.Add(previous[0]);
        }
        return new(NewOwner(actor), wasClosed, needsMarker, removed, nodes, edges, retained);
    }

    internal async ValueTask SetGraphTypeAsync(GraphTypeDeclaration type, GraphTypeChange change,
        TransactionContext context, CancellationToken token, Action? consume = null, Action<long>? reserve = null)
    {
        System.Diagnostics.Debug.Assert(context.IsolationLevel == IsolationLevel.ReadCommitted);
        EnsureActive(context);
        bool closed = type.IsClosed;
        if (change.NeedsMarker && (change.WasClosed || closed))
        { TrackGraphTypeMode(context, type, consume, reserve); }
        if (change.Removed.Count != 0)
        {
            await DeleteAsync(change.Removed, context, token).ConfigureAwait(false);
            AfterGraphTypeMutation?.Invoke("tombstones");
        }
        if (change.NeedsMarker) { await SaveGraphTypeMarkerAsync(closed, context, token).ConfigureAwait(false); }
        foreach (var node in change.Nodes.Values)
        {
            var record = new CatalogRecord(nodeType: node, owner: change.OwnerOf(7, node.IdentifyingLabel));
            await SaveAsync(record, null, context, token).ConfigureAwait(false);
            AfterGraphTypeMutation?.Invoke("node:" + node.IdentifyingLabel);
        }
        foreach (var edge in change.Edges.Values)
        {
            var record = new CatalogRecord(edgeType: edge, owner: change.OwnerOf(8, edge.RelationshipType));
            await SaveAsync(record, null, context, token).ConfigureAwait(false);
            AfterGraphTypeMutation?.Invoke("edge:" + edge.RelationshipType);
        }
    }

    internal async ValueTask ReplaceGraphTypeMarkerAsync(Found marker, GraphTypeDeclaration type, TransactionContext context,
        CancellationToken token, Action consume, Action<long> reserve)
    {
        TrackGraphTypeMode(context, type, consume, reserve);
        await DeleteAsync([marker], context, token).ConfigureAwait(false);
        AfterGraphTypeMutation?.Invoke("tombstones");
        await SaveGraphTypeMarkerAsync(type.IsClosed, context, token).ConfigureAwait(false);
    }

    private async ValueTask SaveGraphTypeMarkerAsync(bool closed, TransactionContext context, CancellationToken token)
    {
        await SaveAsync(new CatalogRecord(graphType: GraphTypeDeclaration.Create().WithMode(closed)), null, context, token).ConfigureAwait(false);
        AfterGraphTypeMutation?.Invoke("marker");
    }
}
