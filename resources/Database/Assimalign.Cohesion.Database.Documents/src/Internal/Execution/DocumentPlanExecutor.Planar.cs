using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    private static IndexKeyRange CellRange(SpatialKeyRange range) =>
        new(IndexKey.FromUInt64(range.Start), IndexKey.FromUInt64(range.End), true, true);

    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>> PlanarCandidatesAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentPlanarRangePath path, DocumentExpressionEvaluator evaluator, CancellationToken token)
    {
        var shape = evaluator.PlanarShape(path.Predicate);
        using var workspace = evaluator.Memory.Reserve();
        // Covering queue, up to 16 * 31 ranges with ancestors, cursor batch
        // and one catalog lookup. The caller adopts the staged list on return.
        workspace.Charge(64 * 1024);
        var cells = DocumentPlanarShape.Grid(path.Index.Planar!.Value);
        var (min, max) = PlanarGeometry.Envelope(shape.Geometry, token)!.Value;
        // Cover accepts only in-grid vertices. Project the envelope endpoints
        // onto the extent before buffering. This can add candidates at a face,
        // but the original shape remains the residual predicate.
        DatabaseCoordinate Clip(DatabaseCoordinate point) => new(Math.Clamp(point.X, cells.Min.X, cells.Max.X),
            Math.Clamp(point.Y, cells.Min.Y, cells.Max.Y));
        var a = Clip(min);
        var b = Clip(max);
        var envelope = a == b ? DatabaseGeometry.Create(DatabaseGeometryKind.Point, [a])
            : DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [a, b]);
        var ranges = cells.Ranges(cells.Cover(envelope, shape.Radius, token));
        var tree = database.Catalog.ResolveIndex(path.Index);
        var snapshot = operation.Context.Snapshot;
        var candidates = new List<DocumentCatalogEntry>();
        // Ranges are disjoint. Each visible version has exactly one key.
        foreach (var range in ranges)
        {
            operation.EnsureActive();
            await using var cursor = tree.OpenCursor(snapshot, CellRange(range), cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
            {
                operation.Session.LastQueryIndexEntriesRead++;
                if (database.Catalog.PostingDocument(path.Index.CollectionId, cursor.CurrentEntryReference, snapshot) is { } entry)
                {
                    workspace.Charge(224L + 2L * entry.Id.Length);
                    candidates.Add(entry);
                }
            }
        }
        return candidates;
    }

    private static async ValueTask<DatabaseResult?> TryPlanarPageAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, DocumentPlanarNearestPath path, DocumentExpressionEvaluator evaluator, CancellationToken token)
    {
        var query = plan.Logical.Query;
        var shape = evaluator.PlanarShape(path.Distance);
        var snapshot = operation.Context.Snapshot;
        bool last = query.OrderBy[0].NullPlacement == OqlNullPlacement.Last;
        using var workspace = evaluator.Memory.Reserve();
        // Shared search queue, retained reference set, range differences, cursor
        // batch, and the OQL queue with catalog identities (strings charged below).
        workspace.Charge(96 * 1024L + 384L * path.Count);
        var tree = database.Catalog.ResolveIndex(path.Index);
        var cells = DocumentPlanarShape.Grid(path.Index.Planar!.Value);
        var winners = new PriorityQueue<DocumentCatalogEntry, PlanarRank>(path.Count);
        // Column types describe the unsliced result. A path may vary across
        // all matching rows. For a star, every point-bearing root is JSON,
        // so one such row and the full NULL partition suffice.
        HashSet<DatabaseType>?[]? observed = null;
        bool allPoints = false;
        if (path.InferTypes)
        {
            workspace.Charge(64L + 512L * plan.Logical.Projections.Count);
            observed = new HashSet<DatabaseType>?[plan.Logical.Projections.Count];
            for (int i = 0; i < observed.Length; i++)
            {
                var projection = plan.Logical.Projections[i];
                if (!DocumentPlanarNearestPath.NeedsInference(projection)) { continue; }
                observed[i] = [];
                allPoints |= projection.Expression is not OqlStarExpression;
            }
        }
        double distance = 0;
        if (!last) { await ReadNullsAsync().ConfigureAwait(false); }
        if (winners.Count < path.Count || path.InferTypes)
        {
            var nearest = await cells.NearestAsync(shape.Geometry.Coordinates[0], 0, Math.Max(1, path.Count - winners.Count),
                int.MaxValue, ScanAsync, ScoreAsync, token).ConfigureAwait(false);
            if (nearest.LimitReached) { return null; }
        }
        if (last && (winners.Count < path.Count || path.InferTypes)) { await ReadNullsAsync().ConfigureAwait(false); }

        // Only the winners need retained content. Restore baseline identity
        // order before the normal projection, ordering and OFFSET stages.
        using var sources = evaluator.Memory.Reserve();
        sources.Charge(128L + 256L * winners.Count);
        var matches = new List<DocumentEvaluationContext>(winners.Count);
        while (winners.TryDequeue(out var entry, out _))
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            using var scratch = evaluator.Memory.Reserve();
            scratch.Charge(128L + entry.Length);
            var document = database.ReadDocument(entry);
            operation.Session.LastQueryDocumentsRead++;
            DocumentIndexKeys.ReserveDom(document.Content, 0, token, scratch.Charge);
            using var json = JsonDocument.Parse(document.Content, new JsonDocumentOptions { MaxDepth = 128 });
            var row = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version,
                query.Projections.Count == 1 && query.Projections[0].Expression is OqlStarExpression ? document.Content : default);
            RetainSource(row, sources, evaluator.Memory);
            matches.Add(row with { Content = json.RootElement.Clone() });
        }
        matches.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        return ExecuteRows(plan.Logical, matches, evaluator, token, observedTypes: observed);

        async ValueTask ReadNullsAsync()
        {
            var key = DocumentPlanarOptions.NullKey;
            await using var cursor = tree.OpenCursor(snapshot, new IndexKeyRange(key, key, true, true), cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false)) { Consider(cursor.CurrentEntryReference, true); }
        }

        async IAsyncEnumerable<ulong> ScanAsync(SpatialKeyRange range, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var cursor = tree.OpenCursor(snapshot, CellRange(range), cancellationToken: cancellationToken);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                ulong reference = cursor.CurrentEntryReference;
                // With data-dependent projections no distance can certify
                // the header. Drain the rings without offering a cutoff.
                if (Consider(reference, false) && !allPoints) { yield return reference; }
            }
        }

        // The core asks for the distance before advancing the cursor. Enlarge
        // only the stopping bound. Near zero, distinct binary64 distances
        // can round to the same decimal (scale 28). Add one decimal quantum
        // and round outward by one binary step. The rank uses the actual value.
        ValueTask<double> ScoreAsync(ulong reference, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Math.BitIncrement(distance + 1e-28));

        bool Consider(ulong reference, bool missing)
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            operation.Session.LastQueryIndexEntriesRead++;
            if (database.Catalog.PostingDocument(path.Index.CollectionId, reference, snapshot) is not { } entry) { return false; }
            using var scratch = evaluator.Memory.Reserve();
            scratch.Charge(128L + entry.Length);
            var document = database.ReadDocument(entry);
            operation.Session.LastQueryDocumentsRead++;
            DocumentIndexKeys.ReserveDom(document.Content, 0, token, scratch.Charge);
            using var json = JsonDocument.Parse(document.Content, new JsonDocumentOptions { MaxDepth = 128 });
            var row = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version);
            if (!evaluator.Matches(query.Predicate, row)) { return false; }
            if (observed is not null)
            {
                for (int i = 0; i < observed.Length; i++)
                {
                    if (observed[i] is not { } types) { continue; }
                    long before = evaluator.Memory.Bytes;
                    try
                    {
                        var value = evaluator.EvaluateProjection(plan.Logical.Projections[i].Expression, row, null,
                            DocumentRowWriter.WritesBareValue(query));
                        var type = GetType(value);
                        if (type != DatabaseType.Null) { types.Add(type); }
                    }
                    finally { evaluator.Memory.Release(evaluator.Memory.Bytes - before); }
                }
            }

            distance = missing ? 0 : shape.Measure(DocumentPlanarOptions.Point(evaluator.Evaluate(path.Distance.Arguments[0], row))!.Value, token);
            // The shared search breaks ties by physical reference. Keep the
            // same bounded window by OQL distance and ordinal document ID.
            var rank = new PlanarRank(missing ? last ? 1 : -1 : 0, DocumentPlanarShape.DecimalDistance(distance), entry.Id);
            if (winners.Count == path.Count)
            {
                winners.TryPeek(out _, out var worst);
                if (rank.CompareTo(worst) <= 0) { return true; }
                workspace.Rewind(workspace.Bytes - 32L - 2L * winners.Dequeue().Id.Length);
            }
            workspace.Charge(32L + 2L * entry.Id.Length);
            winners.Enqueue(entry, rank);
            return true;
        }
    }

    // Reverse comparison keeps the worst retained row at the root.
    private readonly record struct PlanarRank(int Placement, decimal Distance, string Id) : IComparable<PlanarRank>
    {
        public int CompareTo(PlanarRank other)
        {
            int order = other.Placement.CompareTo(Placement);
            if (order == 0) { order = other.Distance.CompareTo(Distance); }
            return order != 0 ? order : string.CompareOrdinal(other.Id, Id);
        }
    }
}
