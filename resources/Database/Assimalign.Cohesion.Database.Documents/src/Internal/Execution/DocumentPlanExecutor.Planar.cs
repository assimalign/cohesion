using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    private static IndexKeyRange CellRange(SpatialKeyRange range) =>
        new(IndexKey.FromUInt64(range.Start), IndexKey.FromUInt64(range.End), true, true);

    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>?> SpatialCandidatesAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentSpatialRangePath path, DocumentSearchLimits limits, DocumentExpressionEvaluator evaluator,
        CancellationToken token)
    {
        // Covering queue, up to 31 ranges per cell with ancestors, cursor batch
        // and one catalog lookup. The caller adopts the staged list on return.
        const int searchBytes = 64 * 1024;
        if (evaluator.Memory.Remaining < searchBytes) { return null; }
        using var workspace = evaluator.Memory.Reserve();
        workspace.Charge(searchBytes);
        SpatialKeyRange[] ranges;
        HashSet<ulong>? seen = null;
        if (path.Index.IsGeo)
        {
            var query = evaluator.GeoShape(path.Predicate);
            if (evaluator.Memory.Remaining < query.Workspace) { return null; }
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
        long entries = 0;
        long bytes = 0;
        long allowed = Math.Min(limits.Bytes, evaluator.Memory.Remaining);
        // Disjoint ranges can still reach several cells of a single geography.
        // A packed catalog reference identifies one version at this snapshot.
        foreach (var range in ranges)
        {
            operation.EnsureActive();
            await using var cursor = tree.OpenCursor(snapshot, CellRange(range), cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false))
            {
                operation.Session.LastQueryIndexEntriesRead++;
                if (++entries > limits.Entries) { return null; }
                ulong reference = cursor.CurrentEntryReference;
                long needed = 0;
                if (seen is not null)
                {
                    if (!seen.Add(reference)) { continue; }
                    needed = 96;
                }
                if (database.Catalog.PostingDocument(path.Index.CollectionId, reference, snapshot) is { } entry && limits.Ids?.Contains(entry.Id) != false)
                {
                    needed += entry.SearchBytes;
                    candidates.Add(entry);
                }
                bytes += needed;
                if (bytes > allowed) { return null; }
                workspace.Charge(needed);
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

    // Ends a search that has read as many documents as the access without the distance reads. The page then
    // costs at most twice as much as without the search.
    private static void CountRead(ref long read, long limit)
    {
        if (read == limit) { throw new DocumentPlanningException("CD05020", ErrorMessages.NestedWorkExceeded); }
        read++;
    }

    // Adds the documents of the page. False when the nearest search stopped at its bound.
    private static async ValueTask<bool> TrySpatialPageAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, DocumentSpatialNearestPath path, DocumentExpressionEvaluator evaluator,
        DocumentNestedExecutionContext? nested, SelectedRows rows, CancellationToken token)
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
        double distance = 0;
        long read = 0;
        if (!last) { await ReadNullsAsync().ConfigureAwait(false); }
        if (winners.Count < path.Count)
        {
            var nearest = await cells.NearestAsync(origin, cells.Srid, Math.Max(1, path.Count - winners.Count),
                int.MaxValue, ScanAsync, ScoreAsync, token).ConfigureAwait(false);
            if (nearest.LimitReached) { return false; }
        }
        if (last && winners.Count < path.Count) { await ReadNullsAsync().ConfigureAwait(false); }

        // Rows with equal distances arrive in the order of their ids.
        using var listed = evaluator.Memory.Reserve();
        listed.Charge(128L + 128L * winners.Count);
        var entries = SortById(winners.UnorderedItems.Select(winner => winner.Element));
        foreach (var row in ReadDocuments(operation, entries, readsContent: true, ReturnsWholeDocument(query), evaluator, token))
        { await rows.AddAsync(row).ConfigureAwait(false); }
        return true;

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
            // nonempty ranges can retain a second batch. Its 64 KiB grant
            // covers 40 KiB of keys, descriptors, array headers and bounds.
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
                await ConsiderAsync(cursor.CurrentEntryReference, true).ConfigureAwait(false);
                if (winners.Count == path.Count)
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
                if (await ConsiderAsync(reference, false).ConfigureAwait(false)) { yield return reference; }
            }
        }

        // The core asks for the distance before advancing the cursor. Enlarge
        // only the stopping bound. Near zero, distinct binary64 distances
        // can round to the same decimal (scale 28). Add one decimal quantum
        // and round outward by one binary step. The rank uses the actual value.
        ValueTask<double> ScoreAsync(ulong reference, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Math.BitIncrement(distance + 1e-28));

        async ValueTask<bool> ConsiderAsync(ulong reference, bool withoutCell)
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            if (database.Catalog.PostingDocument(path.Index.CollectionId, reference, snapshot) is not { } entry ||
                path.IdentityRange?.Contains(entry.Id) == false || retained?.Contains(entry.Id) == true) { return false; }
            if (withoutCell && query.Predicate is null)
            {
                return Rank(entry, true, 0);
            }
            CountRead(ref read, path.MaxDocuments);
            using var scratch = evaluator.Memory.Reserve();
            scratch.Charge(128L + entry.Length);
            using var json = operation.ReadDocument(entry, out _, scratch.Charge, token);
            var row = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version);
            DatabaseGeography? stored = null;
            if (!withoutCell && geo is not null)
            {
                stored = DocumentGeoShape.Read(evaluator.Evaluate(path.Distance.Arguments[0], row), scratch.Charge, token);
                if (stored is null || stored.Geometry.IsEmpty) { return false; }
            }
            if (!await MatchesAsync(query.Predicate, row, null, evaluator, nested).ConfigureAwait(false)) { return false; }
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
