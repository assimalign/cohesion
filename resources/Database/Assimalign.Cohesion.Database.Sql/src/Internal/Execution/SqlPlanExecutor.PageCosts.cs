using System;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private const int sampleThreshold = 1000;
    internal const double ScanMiss = 100, FetchMiss = 100;
    internal const double AdjacentFetch = 10, ScatteredFetch = 18;
    // On a hot heap a filtered global total breaks even near one row in six for
    // adjacent fetches and one in eight for scattered ones. Miss prices still apply.
    private const double storedAggregateScan = 2;

    // Fitting owners are assumed hot. Otherwise the first distinct pages fill
    // the share, after which visits evict pages at the steady-state rate.
    internal static double PageMisses(double pages, double cache, double visits)
    {
        if (pages <= cache || visits <= 0) { return 0; }
        double fill = 2 * pages * cache / (2 * pages - cache);
        return visits <= fill ? 2 * pages * visits / (2 * pages + visits)
            : cache + (visits - fill) * (pages - cache) / pages;
    }

    private double CachePages => _definitions.Engine?.UsesBufferPool == true
        ? _storage.BufferPoolCapacity : double.PositiveInfinity;

    private int OwnerPages(SqlCatalogTable table, SqlCatalogIndex? covering = null)
    {
        if ((covering ?? table.ClusteredIndex) is not { } index)
        { return _storage.GetOwnerPageCount(table.ObjectId); }
        if (!TryResolveSeekTree(table, index, out var tree)) { return 0; }
        int pages = _indexManager.PageCount(index, tree);
        return pages == int.MaxValue ? 0 : pages;
    }

    // Divide the pool equally. A small input consumes at most its own pages.
    private static double CacheShare(double cache, ReadOnlySpan<double> pages)
    {
        if (!double.IsFinite(cache)) { return cache; }
        double share = cache / pages.Length;
        while (true)
        {
            double available = cache;
            int large = 0;
            foreach (double size in pages)
            {
                if (size <= share) { available -= size; }
                else { large++; }
            }
            if (large == 0) { return cache; }
            double next = available / large;
            if (next <= share) { return share; }
            share = next;
        }
    }

    private sealed class PageCost : SqlAccessCost
    {
        internal PageCost(double misses) : base([]) { Misses = misses; }
        internal double Misses { get; }
    }

    internal static double? PricedPages(SqlAccessPath access) => (access switch
    {
        SqlScanPath scan => scan.Cost,
        SqlIndexSeekPath seek => seek.Cost,
        _ => null,
    } as PageCost)?.Misses;

    private readonly record struct ReadPrice(double Work, double? Misses = null, double GroupRows = 0)
    {
        internal SqlAccessCost Evidence(BTreeRangeCount? count)
            => Misses is { } pages ? new PageCost(pages) { Estimate = count } : new SqlAccessCost([]) { Estimate = count };
    }

    private ReadPrice ScanWork(SqlCatalogTable table, double rows, double cache,
        SqlRelationSource source, CancellationToken token, bool storedAggregate = false)
    {
        double cost = rows * (storedAggregate ? storedAggregateScan : SqlLinearJoinSearch.ScanCost);
        if (rows < sampleThreshold && !double.IsFinite(cache)) { return new(cost); }
        var index = double.IsFinite(cache) ? FindCoveredAccess(source, null, token)?.Seek.Index : null;
        int pages = OwnerPages(table, index);
        double missed = pages <= cache ? 0 : pages;
        return new(cost + missed * ScanMiss, missed);
    }

    private ReadPrice RangeWork(SqlCatalogTable table, SqlIndexSeekPath seek, double rows, bool covered,
        SqlStatementContext statement, CancellationToken token, double cache, int prefix = 0,
        Cardinalities? known = null)
    {
        covered |= seek.Index.IsClustered;
        if (rows < sampleThreshold && !double.IsFinite(cache) || seek.IsUniqueEquality)
        { return new(KeyWork(seek, rows, covered)); }
        double pages = OwnerPages(table, covered ? seek.Index : null);
        double size = Math.Max(rows, TableSize(table, null));
        double density = Math.Min(1, pages / Math.Max(1, size));
        double changes = covered ? density : 1;
        double group = 0;
        if (rows >= sampleThreshold && (!covered || prefix != 0))
        {
            KeySample? keys = null;
            if (seek.Keys.IsAll) { known?.Samples?.TryGetValue(seek.Index, out keys); }
            var sample = ObserveRange(table, seek, covered, prefix, statement, token, keys);
            changes = covered ? density : Math.Max(density, sample.Changes);
            if (prefix != 0) { group = sample.Group; }
        }
        double misses = PageMisses(pages, cache, rows * changes);
        double work = KeyWork(seek, rows, covered, changes) + misses * (covered ? ScanMiss : FetchMiss);
        return new(work, misses, group);
    }

    // CountRange returns only totals. Share one short cursor between locality
    // and run length, and never retain a reference into the cursor across moves.
    private (double Changes, double Group) ObserveRange(SqlCatalogTable table, SqlIndexSeekPath seek,
        bool covered, int prefix, SqlStatementContext statement, CancellationToken token, KeySample? keys)
    {
        if (keys is not null && prefix <= 1)
        {
            double locality = keys.PageChanges, run = keys.FirstRun;
            if ((covered || double.IsFinite(locality)) && (prefix == 0 || double.IsFinite(run)))
            { return (locality, run); }
            // One pass serves both the loop price and any driver grouping
            // on this first column.
            prefix = 1;
        }
        var index = seek.Index;
        if (!TryResolveSeekTree(table, index, out var tree)) { return (1, 0); }
        var range = seek.Keys.IsAll ? IndexKeyRange.All : BuildSeekRange(table, seek,
            _definitions.Get(table, token).GetKey(index.ColumnNames).Ordinals, seek.Keys.Count / 2);
        double total = tree.EstimateRange(IndexKeyRange.All);
        double lower = range.Start is null ? 0 : tree.EstimateRange(new(null, range.Start));
        double place = seek.Keys.IsAll ? 0.5 : (lower + tree.EstimateRange(range) * 0.5) / Math.Max(total, 1);
        if (place is > 0 and < 1 && tree.TrySampleKey(place, out var key) &&
            (range.Start is null || key.Encoded.Span.SequenceCompareTo(range.Start.Value.Encoded.Span) > 0) &&
            (range.End is null || key.Encoded.Span.SequenceCompareTo(range.End.Value.Encoded.Span) < 0))
        { range = range with { Start = key, IsStartInclusive = true }; }

        var main = !covered && !index.IsClustered && table.ClusteredIndex is { } clustered &&
            TryResolveSeekTree(table, clustered, out var primary) ? primary : null;
        int count = 0, changes = 0, groups = 0;
        long last = 0;
        byte[]? previous = null;
        IndexKey? location = null;
        int depth = 0;
        var cursor = tree.OpenCursor(statement.Snapshot, range, cancellationToken: token);
        try
        {
            while (count < 64 && cursor.MoveNextAsync(token).GetAwaiter().GetResult())
            {
                if (prefix != 0)
                {
                    var bytes = cursor.CurrentKey.Encoded.Span;
                    var part = bytes[..SqlIndexKeyEncoding.PrefixLength(bytes, index.KeyOrders, prefix)];
                    if (!part.SequenceEqual(previous))
                    {
                        if (count != 0) { groups++; }
                        if (previous?.Length != part.Length) { previous = new byte[part.Length]; }
                        part.CopyTo(previous);
                    }
                }
                if (main is not null)
                {
                    var next = new IndexKey(SqlRowVersions.ReadClusteringKey(cursor.CurrentPayload.Span).ToArray());
                    if (location is { } prior)
                    {
                        var interval = prior.Encoded.Span.SequenceCompareTo(next.Encoded.Span) < 0
                            ? new IndexKeyRange(prior, next, true, true) : new IndexKeyRange(next, prior, true, true);
                        var between = main.CountRange(statement.Snapshot, interval, 128, depth + 1, token);
                        if (!between.IsComplete || between.PagesVisited > depth) { changes++; }
                    }
                    else
                    {
                        depth = main.CountRange(statement.Snapshot, new(next, next, true, true), 2, 32, token).PagesVisited;
                    }
                    location = next;
                }
                else if (!covered)
                {
                    long page = SqlStorage.UnpackLocation(cursor.CurrentEntryReference).PageId.Value;
                    if (count != 0 && last != page) { changes++; }
                    last = page;
                }
                count++;
            }
        }
        finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        double fraction = count <= 1 ? 1 : (double)changes / (count - 1);
        double average = groups == 0 ? 0 : (count - 1d) / groups;
        if (keys is not null && prefix == 1)
        {
            if (!covered) { keys.PageChanges = fraction; }
            keys.FirstRun = average;
        }
        return (fraction, average);
    }
}
