using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // The keys are outside the statement's memory grant, as all of costing is. So they have a limit of their own.
    private const long mostKeyBytes = 1 << 20;

    /// <summary>
    /// Follows the routes of a join to the rows of their target that can be in a result, and lets the join read only these when
    /// that costs less than the table's own path. Their number is known then, so costing chooses the methods of the join for
    /// them.
    /// </summary>
    private SqlJoinPlan FollowRoutes(SqlRoutedJoinPlan join, SqlAccessPath own, Func<SqlRelationSource, SqlAccessPath, SqlAccessPath> choose,
        Func<SqlCatalogTable, SqlIndexSeekPath?, int, BTreeRangeCount?> count, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        int first = join.Target;
        var table = join.Bindings[first].Source.Table!;
        if (own is not (SqlScanPath or SqlIndexSeekPath) || Rows(table, own) is not { } ownRows) { return join; }
        // An index gives a row for the price of four rows of a scan, as everywhere in costing.
        int price = own is SqlScanPath ? 4 : 1;
        long limit = 512, lowest = long.MaxValue;
        SqlJoinKeysPath? best = null;
        // Every path reads so few rows at once.
        if (ownRows is not { IsComplete: true, Count: <= 16 } || own is SqlIndexSeekPath { Keys.Count: > 1 })
        {
            var starts = new List<(SqlJoinRoute Route, SqlIndexSeekPath Path, BTreeRangeCount Rows)>();
            foreach (var route in join.Routes)
            {
                var source = join.Bindings[route.Binding].Source.Table!;
                // Even a whole small dimension can lead to few keys of a much larger
                // table. Price the route against that table before discarding the start.
                var chosen = choose(join.Bindings[route.Binding].Source, route.Start);
                if (chosen is SqlScanPath { Cost.Estimate.IsComplete: true }) { continue; }
                var path = chosen as SqlIndexSeekPath ?? route.Start;
                if (Rows(source, path) is { } rows) { starts.Add((route, path, rows)); }
            }
            starts.Sort((left, right) => left.Rows.Count.CompareTo(right.Rows.Count));
            foreach (var (route, path, rows) in starts) { best = Follow(route, path, rows) ?? best; }
        }
        var inputs = join.Inputs.CopyToArray();
        inputs[first] = inputs[first] with { Access = (SqlAccessPath?)best ?? own };
        if (best is null) { return join with { Inputs = inputs }; }
        // Costing compares the first two tables, and its count of the other one ends at 512 rows. A larger table must not look
        // smaller than the counted keys.
        int other = 1 - first;
        if (best.Estimate.Count is > 512 and var found && inputs[other].Access is SqlScanPath && join.Bindings[other].Source.Table is { } second &&
            count(second, null, (int)Math.Min(2 * found, int.MaxValue)) is { } size)
        {
            inputs[other] = inputs[other] with { Access = new SqlScanPath { Cost = new([]) { Estimate = size } } };
        }
        var steps = join.Steps.CopyToArray();
        steps[0] = join.FirstStep;
        return join with { Inputs = inputs, Steps = steps, FirstBinding = first };

        SqlJoinKeysPath? Follow(SqlJoinRoute route, SqlIndexSeekPath start, BTreeRangeCount rows)
        {
            var source = join.Bindings[route.Binding];
            // A row that the route itself reads is read in vain when the route is given up, so it counts four times.
            if (!rows.IsComplete && !TryCountAll(source.Source.Table!, start, 0, 4, out rows) || !IsCheaper(4 * rows.Count)) { return null; }
            long cost = 4 * rows.Count;
            var evaluator = ExecutionEvaluator(null, cancellationToken);
            var frame = new object?[join.Columns.Count];
            var index = start.Index;
            HashSet<object?[]>? keys = null;
            for (int i = 0; i < route.Steps.Count; i++)
            {
                var (filter, seek) = route.Steps[i];
                int weight = i < route.Steps.Count - 1 ? 4 : 1;
                var target = join.Bindings[seek.InnerBinding];
                if (!TryResolveSeekTree(source.Source.Table!, index, out var tree)) { return null; }
                var next = new HashSet<object?[]>(new GroupKeyComparer(seek.InnerColumns.MapToArray(column => column.Collation ?? _catalog.DefaultCollation)));
                long bytes = 0;
                rows = new(0, true, 0, 0);
                foreach (var (_, values) in keys is null ? SeekRows(source.Source, start, tree, statement, cancellationToken)
                    : KeyRows(source.Source, index, tree, keys, statement, cancellationToken))
                {
                    values.CopyTo(frame, source.Offset);
                    if (!evaluator.Matches(filter, frame) || JoinProbeValues(seek, frame) is not { } key || !next.Add(key)) { continue; }
                    foreach (var value in key) { bytes += 64 + SqlHashJoinTable.ValueBytes(value); }
                    if (bytes > mostKeyBytes || !TryCountAll(target.Source.Table!, new(seek.Index, key), cost, weight, out var matches)) { return null; }
                    cost += weight * matches.Count;
                    rows = new(rows.Count + matches.Count, true, rows.EntriesExamined + matches.EntriesExamined, rows.PagesVisited + matches.PagesVisited);
                }
                (source, index, keys) = (target, seek.Index, next);
            }
            // What this route has read is spent. A better one costs less than the rows that are left to read.
            lowest = rows.Count;
            return new(route with { Start = start }, keys!, rows, own);
        }

        BTreeRangeCount? Rows(SqlCatalogTable counted, SqlAccessPath path) => path switch
        {
            SqlIndexSeekPath { IsUniqueEquality: true } => new(1, true, 0, 0),
            SqlIndexSeekPath { Cost.Estimate: { } known } => known,
            SqlScanPath { Cost.Estimate: { } known } => known,
            _ => count(counted, path as SqlIndexSeekPath, 512),
        };

        // Counts a range to its end, or gives up as soon as its rows cost too much.
        bool TryCountAll(SqlCatalogTable counted, SqlIndexSeekPath seek, long cost, int weight, out BTreeRangeCount rows)
        {
            rows = default;
            for (int most = 512; most > 0 && !rows.IsComplete; most *= 4)
            {
                if (count(counted, seek, most) is not { } more || !IsCheaper(cost + Math.Max(weight * more.Count, more.EntriesExamined / 4))) { return false; }
                rows = more;
            }
            return rows.IsComplete;
        }

        // The own path is counted only as far as it matters.
        bool IsCheaper(long cost)
        {
            while (cost * price > ownRows.Count && !ownRows.IsComplete)
            {
                limit = Math.Max(cost * price, limit * 4);
                if (limit > int.MaxValue || count(table, own as SqlIndexSeekPath, (int)limit) is not { } more) { return false; }
                ownRows = more;
            }
            return cost < lowest && cost * price <= ownRows.Count;
        }
    }

    // The rows that a route leads to. When its index is gone, as after DROP INDEX, the table's own path remains.
    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> JoinKeyRows(SqlRelationSource source, SqlJoinKeysPath path,
        SqlStatementContext statement, CancellationToken cancellationToken, bool target = false)
    {
        var index = path.Route.Steps[^1].Seek.Index;
        return TryResolveSeekTree(source.Table!, index, out var tree) ? KeyRows(source, index, tree, path.Keys, statement, cancellationToken, target)
            : EnumerateRows(source, path.Own, _subqueryValues, statement, cancellationToken, target);
    }

    private IEnumerable<((PageId PageId, int SlotIndex) Location, object?[] Values)> KeyRows(SqlRelationSource source, SqlCatalogIndex index,
        BTreeIndex tree, IReadOnlyCollection<object?[]> keys, SqlStatementContext statement, CancellationToken cancellationToken, bool target = false)
    {
        var ordinals = _definitions.Get(source.Table!, cancellationToken).GetKey(index.ColumnNames).Ordinals;
        foreach (var key in keys)
        {
            foreach (var row in SeekRows(source, new(index, key), tree, statement, cancellationToken, indexOrdinals: ordinals, target: target)) { yield return row; }
        }
    }
}
