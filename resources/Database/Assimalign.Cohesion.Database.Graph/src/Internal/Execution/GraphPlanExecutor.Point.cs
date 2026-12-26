using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    private static async IAsyncEnumerable<(StoredGraphNode Node, StoredGraphRelationship? Edge)> StreamPointSeedsAsync(
        GraphOperation operation, GraphAnchor anchor, GraphPointAnchor probe, GraphPathShape shape,
        IReadOnlyDictionary<string, object?> input, IReadOnlyDictionary<string, object?>? parameters,
        ExpansionBudget budget, [EnumeratorCancellation] CancellationToken token)
    {
        object? upper = null, radius = null;
        bool read = TryReadOperand(probe.Point, operation, input, parameters, out object? first);
        if (read && first is null) { yield break; }
        if (read && probe.Upper is { } corner)
        {
            read = TryReadOperand(corner, operation, input, parameters, out upper);
            if (read && upper is null) { yield break; }
        }
        if (read && probe.Radius is { } limit)
        {
            read = TryReadOperand(limit, operation, input, parameters, out radius);
            if (read && radius is null) { yield break; }
        }

        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(16 * 1024); // bounded cover, inclusive key endpoints and one cursor buffer
        var updates = operation.Updates;
        var snapshot = updates.ReadSnapshot;
        var store = operation.EvaluationContext.Database!.Store;
        double? distance = radius is not null && GraphValueComparer.IsNumber(radius)
            ? Convert.ToDouble(radius, CultureInfo.InvariantCulture) : null;
        if (distance < 0) { yield break; }
        var ranges = read && first is GraphPoint point && upper is null or GraphPoint &&
            (radius is null || distance is double d && double.IsFinite(d))
                ? GraphPointCells.Cover(probe.Index.Extent!, point, upper as GraphPoint, distance, token)
                : null;
        if (ranges is { Length: 0 }) { yield break; }
        bool node = anchor.RelationshipTypes is null;
        if (ranges is null || store.FindPointIndex(probe.Index.Name, snapshot) is not { } tree)
        {
            var scan = anchor with { Value = null };
            var nodes = node ? updates.StreamAnchorAsync(scan, budget, token) : null;
            await foreach (var seed in StreamPathSeedsAsync(operation, scan, shape, nodes, budget, token).ConfigureAwait(false))
            { yield return seed; }
            yield break;
        }

        // Each stored version has one leaf, and cover intervals are disjoint.
        // Retain only identities, restoring the order of the ordinary posting scan.
        var ids = new List<ulong>();
        void Add(ulong id)
        {
            if (ids.Count == ids.Capacity)
            {
                int next = ids.Capacity == 0 ? 4 : checked(ids.Capacity * 2);
                memory.Add(32L + 8L * next);
                ids.Capacity = next;
            }
            ids.Add(id);
        }
        void Visit()
        {
            if (!node) { budget.VisitCandidate(); }
            budget.Consume();
        }
        int srid = ((GraphPoint)first!).Srid;
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            var keys = new IndexKeyRange(GraphPointCells.Key(srid, range.Start, 0),
                GraphPointCells.Key(srid, range.End, ulong.MaxValue), true, true);
            await using var cursor = tree.OpenCursor(snapshot, keys, cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
            {
                Visit();
                if (store.PostingElement(cursor.CurrentEntryReference, snapshot) is { } record &&
                    !updates.HasPendingPoint(node, record.Id)) { Add(record.Id); }
            }
        }
        foreach (ulong id in updates.PendingPoints(anchor, probe.Index.Properties[0], Visit, token)) { Add(id); }
        ids.Sort();
        // As for label and type scans the complete WHERE remains on the match
        // clause. No cell hit, including an equality hit, proves the predicate.
        foreach (ulong id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (node)
            {
                if (updates.FindNode(id) is { } candidate) { yield return (candidate, null); }
                continue;
            }
            if (updates.FindRelationship(id) is not { } edge) { continue; }
            var direction = shape.Segments[anchor.NodeIndex].Body.Edge!.Direction;
            memory.RetainValue(edge.Properties, token);
            try
            {
                ulong left = direction == GqlPatternDirection.Incoming ? edge.TargetId : edge.SourceId;
                if (updates.FindNode(left) is { } start) { yield return (start, edge); }
                if (direction is GqlPatternDirection.Undirected or GqlPatternDirection.LeftOrRight && edge.SourceId != edge.TargetId &&
                    updates.FindNode(edge.TargetId) is { } other) { yield return (other, edge); }
            }
            finally { memory.ReleaseValue(edge.Properties); }
        }
    }
}
