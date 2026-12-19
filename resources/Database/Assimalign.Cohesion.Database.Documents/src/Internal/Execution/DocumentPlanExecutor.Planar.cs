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

    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>> SpatialCandidatesAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentSpatialRangePath path, DocumentExpressionEvaluator evaluator, CancellationToken token)
    {
        using var workspace = evaluator.Memory.Reserve();
        // Covering queue, up to 31 ranges per cell with ancestors, cursor batch
        // and one catalog lookup. The caller adopts the staged list on return.
        workspace.Charge(64 * 1024);
        SpatialKeyRange[] ranges;
        HashSet<ulong>? seen = null;
        if (path.Index.IsGeo)
        {
            var query = evaluator.GeoShape(path.Predicate);
            workspace.Charge(query.Workspace);
            var grid = DocumentGeoShape.Grid;
            ranges = grid.Ranges(grid.Cover(query.Geography, query.Metres, token));
            seen = [];
        }
        else
        {
            ranges = PlanarRanges(path, evaluator.PlanarShape(path.Predicate), token);
        }
        var tree = database.Catalog.ResolveIndex(path.Index);
        var snapshot = operation.Context.Snapshot;
        var candidates = new List<DocumentCatalogEntry>();
        // Disjoint ranges can still reach several cells of a single geography.
        // A packed catalog reference identifies one version at this snapshot.
        foreach (var range in ranges)
        {
            operation.EnsureActive();
            await using var cursor = tree.OpenCursor(snapshot, CellRange(range), cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
            {
                operation.Session.LastQueryIndexEntriesRead++;
                ulong reference = cursor.CurrentEntryReference;
                if (seen is not null)
                {
                    if (seen.Contains(reference)) { continue; }
                    workspace.Charge(96);
                    seen.Add(reference);
                }
                if (database.Catalog.PostingDocument(path.Index.CollectionId, reference, snapshot) is { } entry)
                {
                    workspace.Charge(224L + 2L * entry.Id.Length);
                    candidates.Add(entry);
                }
            }
        }
        return candidates;
    }

    private static SpatialKeyRange[] PlanarRanges(DocumentSpatialRangePath path, DocumentPlanarShape shape, CancellationToken token)
    {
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
        return cells.Ranges(cells.Cover(envelope, shape.Radius, token));
    }

    private static async ValueTask<DatabaseResult?> TrySpatialPageAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, DocumentSpatialNearestPath path, DocumentExpressionEvaluator evaluator, CancellationToken token)
    {
        var query = plan.Logical.Query;
        var geo = path.Index.IsGeo ? evaluator.GeoShape(path.Distance) : null;
        var shape = geo is null ? evaluator.PlanarShape(path.Distance) : default;
        var snapshot = operation.Context.Snapshot;
        bool last = query.OrderBy[0].NullPlacement == OqlNullPlacement.Last;
        using var workspace = evaluator.Memory.Reserve();
        // Shared search queue, retained reference set, range differences, cursor
        // batch, and the OQL queue with catalog identities (strings charged below).
        workspace.Charge(96 * 1024L + 384L * path.Count);
        var tree = database.Catalog.ResolveIndex(path.Index);
        var cells = geo is null ? DocumentPlanarShape.Grid(path.Index.Planar!.Value) : DocumentGeoShape.Grid;
        var origin = (geo?.Geography.Geometry ?? shape.Geometry).Coordinates[0];
        // Track only retained identities. Once evicted, the same distance and
        // identity cannot beat the improving cutoff on a later cell.
        HashSet<string>? retained = geo is null ? null : new(StringComparer.Ordinal);
        var winners = new PriorityQueue<DocumentCatalogEntry, SpatialRank>(path.Count);
        // Column types describe the unsliced result. A path may vary across
        // all matching rows. For a star, every indexed root is JSON,
        // so one such row and the full NULL partition suffice.
        HashSet<DatabaseType>?[]? observed = null;
        bool allShapes = false;
        if (path.InferTypes)
        {
            workspace.Charge(64L + 512L * plan.Logical.Projections.Count);
            observed = new HashSet<DatabaseType>?[plan.Logical.Projections.Count];
            for (int i = 0; i < observed.Length; i++)
            {
                var projection = plan.Logical.Projections[i];
                if (!DocumentSpatialNearestPath.NeedsInference(projection)) { continue; }
                observed[i] = [];
                allShapes |= projection.Expression is not OqlStarExpression;
            }
        }
        double distance = 0;
        if (!last) { await ReadNullsAsync().ConfigureAwait(false); }
        if (winners.Count < path.Count || path.InferTypes)
        {
            var nearest = await cells.NearestAsync(origin, cells.Srid, Math.Max(1, path.Count - winners.Count),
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
            // Both exact distance functions map a missing operand to NULL.
            // Merge the two input kinds by ordinal ID to preserve that single
            // tie, including a page boundary in the middle of either list.
            await using var missing = tree.OpenCursor(snapshot, DocumentSpatialKeys.MissingRange, cancellationToken: token);
            await using var other = tree.OpenCursor(snapshot, DocumentSpatialKeys.NullRange, cancellationToken: token);
            bool hasMissing = await AdvanceAsync(missing).ConfigureAwait(false);
            bool hasOther = await AdvanceAsync(other).ConfigureAwait(false);
            // The 96 KiB search workspace is idle during this merge and
            // covers both initial probes and one full cursor. Only two
            // nonempty ranges can retain a second set of 64 owned keys.
            using var buffers = evaluator.Memory.Reserve();
            if (hasMissing && hasOther) { buffers.Charge(64L * (32 + BTreeIndex.MaxKeyLength)); }
            ReadOnlyMemory<byte> boundary = default;
            while (hasMissing || hasOther)
            {
                bool takeMissing = !hasOther || hasMissing &&
                    missing.CurrentKey.Encoded.Span[1..].SequenceCompareTo(other.CurrentKey.Encoded.Span[1..]) < 0;
                var cursor = takeMissing ? missing : other;
                var suffix = cursor.CurrentKey.Encoded[1..];
                if (!boundary.IsEmpty && !suffix.Span.SequenceEqual(boundary.Span)) { break; }
                Consider(cursor.CurrentEntryReference, true);
                if (!path.InferTypes && winners.Count == path.Count)
                {
                    // Only a truncated ID can tie another visible posting.
                    // Finish just that group using the full catalog IDs.
                    if (cursor.CurrentKey.Length < BTreeIndex.MaxKeyLength) { break; }
                    boundary = suffix;
                }
                if (takeMissing) { hasMissing = await AdvanceAsync(missing).ConfigureAwait(false); }
                else { hasOther = await AdvanceAsync(other).ConfigureAwait(false); }
            }

            async ValueTask<bool> AdvanceAsync(BTreeCursor cursor)
            {
                if (!await cursor.MoveNextAsync(token).ConfigureAwait(false)) { return false; }
                operation.Session.LastQueryIndexEntriesRead++;
                return true;
            }
        }

        async IAsyncEnumerable<ulong> ScanAsync(SpatialKeyRange range, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var cursor = tree.OpenCursor(snapshot, CellRange(range), cancellationToken: cancellationToken);
            while (await cursor.MoveNextAsync(cancellationToken).ConfigureAwait(false))
            {
                operation.Session.LastQueryIndexEntriesRead++;
                ulong reference = cursor.CurrentEntryReference;
                // With data-dependent projections no distance can certify
                // the header. Drain the rings without offering a cutoff.
                if (Consider(reference, false) && !allShapes) { yield return reference; }
            }
        }

        // The core asks for the distance before advancing the cursor. Enlarge
        // only the stopping bound. Near zero, distinct binary64 distances
        // can round to the same decimal (scale 28). Add one decimal quantum
        // and round outward by one binary step. The rank uses the actual value.
        ValueTask<double> ScoreAsync(ulong reference, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Math.BitIncrement(distance + 1e-28));

        bool Consider(ulong reference, bool withoutCell)
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            if (database.Catalog.PostingDocument(path.Index.CollectionId, reference, snapshot) is not { } entry ||
                retained?.Contains(entry.Id) == true) { return false; }
            if (withoutCell && query.Predicate is null && observed is null)
            {
                return Rank(entry, true, 0);
            }
            using var scratch = evaluator.Memory.Reserve();
            scratch.Charge(128L + entry.Length);
            var document = database.ReadDocument(entry);
            operation.Session.LastQueryDocumentsRead++;
            DocumentIndexKeys.ReserveDom(document.Content, 0, token, scratch.Charge);
            using var json = JsonDocument.Parse(document.Content, new JsonDocumentOptions { MaxDepth = 128 });
            var row = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version);
            DatabaseGeography? stored = null;
            if (!withoutCell && geo is not null)
            {
                stored = DocumentGeoShape.Read(evaluator.Evaluate(path.Distance.Arguments[0], row), scratch.Charge, token);
                if (stored is null || stored.Geometry.IsEmpty) { return false; }
            }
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

            distance = withoutCell ? 0 : geo is not null ? geo.Measure(stored!, token)!.Value
                : shape.Measure(DocumentPlanarOptions.Point(evaluator.Evaluate(path.Distance.Arguments[0], row))!.Value, token);
            return Rank(entry, withoutCell, distance);
        }

        bool Rank(DocumentCatalogEntry entry, bool withoutCell, double score)
        {
            // The shared search breaks ties by physical reference. Keep the
            // same bounded window by OQL distance and ordinal document ID.
            var rank = new SpatialRank(withoutCell ? last ? 1 : -1 : 0, DocumentPlanarShape.DecimalDistance(score), entry.Id);
            if (winners.Count == path.Count)
            {
                winners.TryPeek(out _, out var worst);
                if (rank.CompareTo(worst) <= 0) { return true; }
                string removed = winners.Dequeue().Id;
                retained?.Remove(removed);
                workspace.Rewind(workspace.Bytes - 32L - 2L * removed.Length);
            }
            workspace.Charge(32L + 2L * entry.Id.Length);
            retained?.Add(entry.Id);
            winners.Enqueue(entry, rank);
            return true;
        }
    }

    // Reverse comparison keeps the worst retained row at the root.
    private readonly record struct SpatialRank(int Placement, decimal Distance, string Id) : IComparable<SpatialRank>
    {
        public int CompareTo(SpatialRank other)
        {
            int order = other.Placement.CompareTo(Placement);
            if (order == 0) { order = other.Distance.CompareTo(Distance); }
            return order != 0 ? order : string.CompareOrdinal(other.Id, Id);
        }
    }
}
