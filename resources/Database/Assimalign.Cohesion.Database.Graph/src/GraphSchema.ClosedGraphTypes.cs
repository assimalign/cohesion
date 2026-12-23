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
    /// <summary>
    /// Reads the enforcement mode at the session's snapshot.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The mode of the current graph type, or null when no type is set.</returns>
    /// <exception cref="DatabaseException">The session is unavailable or its transaction refuses statements.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The read was canceled.</exception>
    public ValueTask<GraphTypeMode?> GetGraphTypeModeAsync(CancellationToken cancellationToken = default)
        => _database.RunAsync(_session, op => new ValueTask<GraphTypeMode?>(
            _database.Catalog.GetGraphTypeMarker(op.Context.Snapshot)?.Record.GraphType is { } marker
                ? marker.IsClosed ? GraphTypeMode.Closed : GraphTypeMode.Open : null), cancellationToken);

    /// <summary>
    /// Validates the stored graph and atomically closes the current graph type.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after commit. Closing an already closed type is idempotent.</returns>
    /// <exception cref="DatabaseException">No type is set (CG03011), stored data violates the type (CG03010), a validation budget is exhausted (CG05004 or CG05020), or schema DDL is inside an explicit transaction (CG04025).</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale (CG04007).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask CloseGraphTypeAsync(CancellationToken cancellationToken = default)
        => WriteAsync(op => ChangeGraphTypeModeCoreAsync(op, true, cancellationToken), cancellationToken);

    /// <summary>
    /// Reopens the current graph type without validating its members.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Completion after commit. An absent type remains absent.</returns>
    /// <exception cref="DatabaseException">Session state or the explicit-transaction DDL policy (CG04025) refuses the operation.</exception>
    /// <exception cref="DatabaseTransactionAbortedException">The snapshot is stale (CG04007).</exception>
    /// <exception cref="DatabaseTransactionCommitUnconfirmedException">Commit durability could not be confirmed.</exception>
    /// <exception cref="DatabaseOfflineException">The database is offline (CG06012).</exception>
    /// <exception cref="ObjectDisposedException">The database is disposed.</exception>
    /// <exception cref="OperationCanceledException">The operation was canceled.</exception>
    public ValueTask OpenGraphTypeAsync(CancellationToken cancellationToken = default)
        => WriteAsync(op => ChangeGraphTypeModeCoreAsync(op, false, cancellationToken), cancellationToken);

    private static DatabaseException MissingTypeForClose() => DatabaseException.CreateGraphFailure("CG03011", ErrorMessages.GraphTypeAbsentForClose);

    private async ValueTask ChangeGraphTypeModeCoreAsync(GraphOperation op, bool closed, CancellationToken token)
    {
        using var memory = new GraphMemoryOwner(op.QueryBudget!.Memory);
        op.QueryBudget.Consume();
        // OPEN is the escape from validation budgets. Its keyed marker read holds
        // one fixed-size record, regardless of the declarations or data in the database.
        var marker = _database.Catalog.GetGraphTypeMarker(op.Context.Snapshot, closed ? memory.Add : null);
        if (marker is null)
        {
            if (closed) { throw MissingTypeForClose(); }
            return;
        }
        var type = marker.Value.Record.GraphType!;
        if (type.IsClosed == closed) { return; }
        if (closed) { type = _database.Catalog.LoadGraphType(marker.Value, op.Context.Snapshot, memory.Add, out _); }
        await PublishGraphTypeModeAsync(op, type, marker.Value, closed, memory, token).ConfigureAwait(false);
    }

    private async ValueTask PublishGraphTypeModeAsync(GraphOperation op, GraphTypeDeclaration previous, GraphCatalog.Found marker,
        bool closed, GraphMemoryOwner memory, CancellationToken token)
    {
        var next = previous.WithMode(closed);
        if (closed)
        {
            ValidateClosedGraphType(op, next, token);
            ReserveClosedRoutes(memory, next);
        }
        op.AssertGraphTypePublication();
        await _database.Catalog.ReplaceGraphTypeMarkerAsync(marker, next, op.Context, token, op.QueryBudget!.Consume, memory.Add).ConfigureAwait(false);
    }

    private static void ReserveClosedRoutes(GraphMemoryOwner memory, GraphTypeDeclaration type)
        => memory.Add(256L + 512L * type.EdgeTypes.Count);

    private static bool RemovesClosedRule(Dictionary<string, GraphNodeType> oldNodes, Dictionary<string, GraphNodeType> nodes,
        Dictionary<string, GraphEdgeType> oldEdges, Dictionary<string, GraphEdgeType> edges,
        GraphPlanExecutor.ExpansionBudget budget, CancellationToken token)
    {
        foreach (var old in oldNodes.Values)
        {
            token.ThrowIfCancellationRequested();
            budget.Consume();
            if (!nodes.TryGetValue(old.IdentifyingLabel, out var next) ||
                RemovesName(old.ImpliedLabels, next.ImpliedLabels, static label => label) ||
                RemovesName(old.Properties, next.Properties, static property => property.Name)) { return true; }
        }
        foreach (var old in oldEdges.Values)
        {
            token.ThrowIfCancellationRequested();
            budget.Consume();
            if (!edges.TryGetValue(old.RelationshipType, out var next) ||
                RemovesName(old.Properties, next.Properties, static property => property.Name)) { return true; }
        }
        return false;

        // Immutable declarations already sort their names ordinally. Each old name
        // must match before either sequence ends or the replacement passes its name.
        bool RemovesName<T>(IReadOnlyList<T> previous, IReadOnlyList<T> current, Func<T, string> name)
        {
            int next = 0;
            for (int old = 0; old < previous.Count; old++)
            {
                token.ThrowIfCancellationRequested();
                budget.Consume();
                string oldName = name(previous[old]);
                while (true)
                {
                    if (next == current.Count) { return true; }
                    token.ThrowIfCancellationRequested();
                    budget.Consume();
                    int comparison = string.CompareOrdinal(name(current[next++]), oldName);
                    if (comparison > 0) { return true; }
                    if (comparison == 0) { break; }
                }
            }
            return false;
        }
    }

    private void ValidateClosedGraphType(GraphOperation op, GraphTypeDeclaration type, CancellationToken token)
    {
        var budget = op.QueryBudget!;
        bool chargeMemory = !_database.Catalog.SkipClosedValidationMemoryCharge;
        Action visit = _database.Catalog.SkipClosedValidationWorkCharge ? static () => { } : budget.Consume;
        using var directoryMemory = new GraphMemoryOwner(budget.Memory);
        Action<long> reserve = chargeMemory ? directoryMemory.Add : static _ => { };

        reserve(256L + 192L * type.NodeTypes.Count + 128L * type.EdgeTypes.Count);
        var nodes = type.NodeTypes.ToDictionary(item => item.IdentifyingLabel, StringComparer.Ordinal);
        var edges = type.EdgeTypes.ToDictionary(item => item.RelationshipType, StringComparer.Ordinal);
        var allowedLabels = new HashSet<string>(nodes.Keys, StringComparer.Ordinal);
        foreach (var nodeType in type.NodeTypes)
        {
            token.ThrowIfCancellationRequested();
            visit();
            reserve(64L * nodeType.ImpliedLabels.Count);
            foreach (string label in nodeType.ImpliedLabels) { visit(); allowedLabels.Add(label); }
        }
        var store = _database.Store;
        var latest = _database.LatestSnapshot(op.Context);
        // Seek undeclared names first. Empty or entirely historical ranges are harmless.
        foreach (string label in store.GetStoredTokenNames(false, token, visit, reserve))
        {
            token.ThrowIfCancellationRequested();
            if (allowedLabels.Contains(label)) { continue; }
            using var cursor = new GraphMemoryOwner(budget.Memory);
            foreach (var node in store.StreamLabels([label], latest, token, visit, chargeMemory ? cursor.Add : null))
            { CheckNode(node); }
        }
        var names = store.GetStoredTokenNames(true, token, visit, reserve);
        foreach (string name in names)
        {
            token.ThrowIfCancellationRequested();
            if (!edges.ContainsKey(name)) { ScanEdges(name, null); }
        }

        // Label postings cannot find an unlabeled node. The identity scan also resolves
        // label and property unions against each node's own matching identifying labels.
        foreach (var node in store.StreamNodesForClosedType(latest, token, visit, reserve)) { CheckNode(node); }
        foreach (var edge in type.EdgeTypes)
        {
            token.ThrowIfCancellationRequested();
            visit();
            ScanEdges(edge.RelationshipType, edge);
        }

        void CheckNode(StoredGraphNode node)
        {
            using var member = chargeMemory ? new GraphMemoryOwner(budget.Memory) : null;
            member?.RetainValue(GraphDatabase.Materialize(node), token);
            member?.Add(48L + 8L * node.Labels.Count);
            var matching = new List<GraphNodeTypeDeclaration>(node.Labels.Count);
            try
            {
                var assigned = op.Updates.AssignExisting(node, token);
                foreach (string label in node.Labels)
                {
                    visit();
                    if (nodes.TryGetValue(label, out var match))
                    {
                        matching.Add(match);
                        foreach (var _ in match.Properties) { visit(); }
                        foreach (var _ in match.ImpliedLabels) { visit(); }
                        GraphDatabase.ValidateNodeType(match, node.Labels, assigned, false, existingData: true);
                    }
                }
                foreach (var _ in node.Properties) { visit(); }
                GraphDatabase.ValidateClosedNode(matching, node.Labels, assigned, false);
            }
            catch (DatabaseException error) when (ConformanceFailure(error))
            { throw ExistingViolation(ErrorMessages.ClosedGraphTypeExistingNode, node.Id, error); }
        }

        void ScanEdges(string name, GraphEdgeTypeDeclaration? edgeType)
        {
            using var cursor = new GraphMemoryOwner(budget.Memory);
            foreach (var edge in store.StreamRelationshipTypes([name], latest, token, visit, chargeMemory ? cursor.Add : null))
            {
                using var member = chargeMemory ? new GraphMemoryOwner(budget.Memory) : null;
                member?.RetainValue(GraphDatabase.Materialize(edge), token);
                try
                {
                    foreach (var _ in edge.Properties) { visit(); }
                    var assigned = op.Updates.AssignExisting(edge, token);
                    GraphDatabase.ValidateClosedEdge(name, edgeType, assigned);
                    visit();
                    var source = store.FindNode(edge.SourceId, latest);
                    var target = source;
                    if (edge.SourceId != edge.TargetId) { visit(); target = store.FindNode(edge.TargetId, latest); }
                    if (source is { } from) { member?.RetainValue(GraphDatabase.Materialize(from), token); }
                    if (target is { } to && edge.SourceId != edge.TargetId) { member?.RetainValue(GraphDatabase.Materialize(to), token); }
                    foreach (var _ in edgeType!.Properties) { visit(); }
                    GraphDatabase.ValidateEdgeType(edgeType, source?.Labels ?? [], target?.Labels ?? [], assigned, false, existingData: true);
                }
                catch (DatabaseException error) when (ConformanceFailure(error))
                { throw ExistingViolation(ErrorMessages.ClosedGraphTypeExistingEdge, edge.Id, error); }
            }
        }
    }

    private static bool ConformanceFailure(DatabaseException error)
        => error.Diagnostics.Count != 0 && error.Diagnostics[0].Code is "CG03003" or "CG03010" or "CG03014";

    private static DatabaseException ExistingViolation(string format, ulong id, DatabaseException error, string code = "CG03010")
        => DatabaseException.CreateGraphFailure(code, string.Format(CultureInfo.CurrentCulture, format, id, error.Diagnostics[0].Message));
}
