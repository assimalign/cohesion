using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // The winners stay in memory. A larger page reads much of the table in any case.
    private const int nearestLimit = 4096;

    // The search reads empty ranges around the origin before it finds a row.
    private const int nearestMinimum = 512;

    // The terms of a spatial filter that the plan counts and keeps.
    private const int nearestTerms = 1024;

    // The entries of a covering index that the plan counts.
    private const int nearestEntries = 4096;

    // Costs in rows of a scan. The search looks up the ranges and the terms of its cells, and fetches each row
    // by its reference.
    private const int nearestRangeCost = 2;
    private const int nearestTermCost = 4;
    private const int nearestFetchCost = 8;

    // Sets the search, or the reason why the statement sorts. Reads counters, no row.
    private SqlNearestSelectPlan ChooseNearest(SqlNearestSelectPlan plan, SqlStatementContext statement, CancellationToken token)
    {
        if (plan.Reason is not null) { return plan; }
        SqlNearestSelectPlan.IsDistance(SqlNearestSelectPlan.Key(plan, 0), out var input, out var operand);
        var table = plan.Table;
        var column = table.Columns[input.Ordinal];
        SqlCatalogIndex? index = null;
        foreach (var candidate in _catalog.GetPlanningIndexes(table.ObjectId))
        {
            if (candidate.Spatial is not null && candidate.ColumnNames[0].Equals(column.Name, StringComparison.OrdinalIgnoreCase))
            { index = candidate; break; }
        }
        if (index is null) { return Sort("column has no spatial index"); }
        var seek = plan.Access is SqlCoveredIndexPath covered ? covered.Seek : plan.Access as SqlIndexSeekPath;
        if (seek is not null && UniqueEquality(seek) is not null) { return Sort("unique seek"); }
        if (plan.Access is SqlFullTextPath) { return Sort("full-text search selects the rows"); }
        if (!SpatialArgument(operand)) { return Sort("origin is not a literal or parameter"); }
        double limit = CostCount(plan.Limit, 0), count = limit + CostCount(plan.Offset, 0);
        if (limit == 0) { return Sort("LIMIT 0"); }
        if (double.IsPositiveInfinity(count)) { return Sort("LIMIT or OFFSET is not a literal or parameter"); }
        if (count > nearestLimit) { return Sort("LIMIT plus OFFSET exceeds 4096"); }

        object? value;
        try { value = ExecutionEvaluator(null, token).Evaluate(operand, []); }
        catch (DatabaseException failure) when (failure is not SqlDefinitionChangedException) { return Sort("invalid origin"); }
        catch (ArithmeticException) { return Sort("invalid origin"); }
        var grid = SqlSpatialIndex.Grid(index.Spatial!, column);
        if (grid.IsGeography ? value is not DatabaseGeography : value is not DatabaseGeometry) { return Sort("origin is NULL"); }
        var shape = SqlSpatial.Shape(value!);
        if (shape.Kind != DatabaseGeometryKind.Point || shape.IsEmpty) { return Sort("origin is not one point"); }
        if (shape.Srid != grid.Srid) { return Sort("origin SRID differs from declared SRID"); }
        var origin = shape.Coordinates[0];
        if (!grid.IsGeography && !(origin.X >= grid.Min.X && origin.X <= grid.Max.X && origin.Y >= grid.Min.Y && origin.Y <= grid.Max.Y))
        { return Sort("origin is outside the index extent"); }
        if (!_catalog.TryGetTable(table.Schema, table.Name, out var current) || !ReferenceEquals(current, table) ||
            !_indexManager.TryGetPosting(table.ObjectId, index.Name, out var posting, statement.Snapshot) ||
            !_catalog.TryGetIndex(table.ObjectId, index.Name, out var live) || !ReferenceEquals(index, live))
        { return Sort("index unavailable on this snapshot"); }

        // The document directory supplies the row count for comparison with the other plan.
        double rows = posting.GetCounters(SqlSpatialIndex.Overflow).EntryCount;
        double fetched = rows;
        if (plan.Access is SqlSpatialPath spatial)
        {
            // The filter reads about one row for each term, or fewer when shapes have several cells. The sort of
            // a small filter reads these terms.
            IndexKey[] terms = [.. SpatialTerms(spatial, token).Take(nearestTerms)];
            if (terms.Length < nearestTerms) { plan = plan with { Access = spatial with { Terms = terms } }; }
            fetched = terms.Length;
        }
        else if (seek is not null && (!seek.Keys.IsAll || seek.Index.Predicate is not null))
        {
            // A covering index is chosen without a count.
            bool changed = false;
            fetched = Estimate(seek.Cost?.Estimate ?? ProbeRange(table, seek, statement, token, ref changed, nearestEntries));
        }
        // The entries of a covering index hold the rows. Another index fetches each row.
        int read = plan.Access is not SqlCoveredIndexPath && fetched * nearestFetchCost < rows ? nearestFetchCost : 1;
        if (read > 1 || plan.Access is SqlCoveredIndexPath) { rows = Math.Min(rows, fetched); }
        var path = new SqlNearestPath(index, posting, grid, origin, (int)count, (long)rows, read, KeepsTies(plan.Access, table));
        return path.WorkLimit < nearestMinimum + 4 * (nearestFetchCost + 1) * count
            ? Sort("too few rows for this LIMIT") : plan with { Path = path };

        SqlNearestSelectPlan Sort(string reason) => plan with { Reason = reason };

        // Reference order is stable for record pages, spatial candidates and
        // entries of one B-tree key. Main-tree scans instead break ties by key.
        static bool KeepsTies(SqlAccessPath access, SqlCatalogTable table) => access is SqlSpatialPath ||
            access is SqlScanPath && table.ClusteredIndex is null ||
            access is SqlIndexSeekPath seek && seek.Keys.FixedCount == seek.Index.ColumnNames.Count;
    }

    // The rows of the first LIMIT plus OFFSET places in the order of the sort. Null when the search read too
    // many rows, found no memory, cannot order a tie or failed: no row has escaped, and the caller sorts.
    private IEnumerable<object?[]>? TryNearest(SqlNearestSelectPlan plan, SqlNearestPath path, SqlExpressionEvaluator evaluator,
        SqlStatementContext statement, CancellationToken token)
    {
        var metrics = statement.Metrics;
        var work = metrics.Analysis(path);
        long budget = _definitions.StatementMemoryBudget;
        // The search queue, its result, one posting cursor and the ranges of a ring.
        long workspace = 64 * 1024 + 160L * path.Count;
        // One extra NULL or secondary-range result detects a tie at the cutoff.
        int count = path.KeepsTies ? path.Count : path.Count + 1;
        if (metrics.RemainingHashMemory(budget, workspace + 320) < workspace + 320) { return GiveUp(); }
        using var memory = new SqlDmlMemory(metrics, budget);
        memory.Reserve(workspace);

        var table = plan.Table;
        bool byMain = !path.KeepsTies && table.ClusteredIndex is not null &&
            plan.Access is SqlScanPath or SqlIndexSeekPath { Index.IsClustered: true } or
                SqlCoveredIndexPath { Seek.Index.IsClustered: true };
        var key = SqlNearestSelectPlan.Key(plan, 0)!;
        SqlNearestSelectPlan.IsDistance(key, out var column, out _);
        var defaults = _definitions.Get(table, token).MissingValues;
        bool nullsFirst = plan.OrderBy[0].NullsFirst;
        bool overflowRead = path.Grid.IsGeography;
        long spent = 0;
        long visited = 0;
        long admitted = 0;
        double distance = 0;
        var seen = new HashSet<SqlRowId>();
        var unmeasured = new List<SqlRowId>();
        IReadOnlyList<SpatialNearestMatch> matches = [];

        try
        {
            if (nullsFirst && !ReadUnmeasured(count)) { return GiveUp(); }
            int needed = (byMain ? path.Count : count) - unmeasured.Count;
            if (needed > 0)
            {
                if (byMain)
                {
                    // Cell search stops only when the lower bound of every unread cell
                    // is strictly greater than the last distance. Count all candidates
                    // at or below it. Asking for one more winner can open a whole ring.
                    var scores = new List<double>();
                    matches = Search(needed, (_, _) =>
                    {
                        memory.Reserve(16);
                        scores.Add(distance);
                        return new(distance);
                    });
                    if (matches.Count == needed && scores.Count > needed)
                    {
                        double cutoff = matches[^1].Distance;
                        int inside = 0;
                        foreach (double score in scores)
                        {
                            token.ThrowIfCancellationRequested();
                            if (score <= cutoff && ++inside > needed) { return GiveUp(); }
                        }
                    }
                }
                else { matches = Search(needed, (_, _) => new(distance)); }
            }
            else if (path.Grid.IsGeography)
            {
                // The sort fails on an invalid geography. Its cover has the root of each face.
                foreach (SqlRowId reference in Postings(IndexKey.FromUInt64(path.Grid.CellAt(path.Origin, 0).Id))) { Admits(reference, measure: true); }
            }
            int remaining = count - matches.Count;
            if (byMain && matches.Count == path.Count) { remaining = 0; }
            if (Exhausted() || !nullsFirst && !ReadUnmeasured(remaining)) { return GiveUp(); }
            if (byMain)
            {
                int firstMeasured = nullsFirst ? unmeasured.Count : 0;
                if (matches.Count + unmeasured.Count > path.Count) { return GiveUp(); }

                var rows = new SqlRowId[matches.Count + unmeasured.Count];
                if (nullsFirst) { unmeasured.CopyTo(rows); }
                else if (unmeasured.Count != 0) { unmeasured.CopyTo(rows, matches.Count); }
                for (int start = 0; start < matches.Count;)
                {
                    int end = start;
                    do
                    {
                        rows[firstMeasured + end] = new SqlRowId(matches[end].EntryReference);
                        end++;
                    } while (end < matches.Count && matches[end].Distance == matches[start].Distance);
                    OrderByMain(rows, firstMeasured + start, end - start);
                    start = end;
                }
                OrderByMain(rows, nullsFirst ? 0 : matches.Count, unmeasured.Count);
                return FetchPostings(plan.Source, rows, statement, token).Select(row => row.Values);
            }
            for (int i = 1; !path.KeepsTies && i < matches.Count; i++)
            { if (matches[i].Distance == matches[i - 1].Distance) { return GiveUp(); } }
        }
        // The statement has no memory for one more row, or a row fails. The sort may not read that row, for
        // example outside an index range of WHERE. It decides.
        catch (DatabaseException failure) when (failure is not SqlDefinitionChangedException) { return GiveUp(); }

        var measured = matches.Select(match => new SqlRowId(match.EntryReference));
        SqlRowId[] references = [.. nullsFirst ? unmeasured.Concat(measured) : measured.Concat(unmeasured)];
        return FetchPostings(plan.Source, references, statement, token).Select(row => row.Values);

        // The search asks for the distance of a reference before it asks for the next one.
        SpatialNearestMatch[] Search(int limit, Func<ulong, CancellationToken, ValueTask<double>> score)
            => path.Grid.NearestAsync(path.Origin, path.Grid.Srid, limit, int.MaxValue,
                (range, _) => Candidates(range).ToAsyncEnumerable(), score, token).AsTask().GetAwaiter().GetResult().Matches;

        void OrderByMain(SqlRowId[] rows, int start, int length)
        {
            if (length < 2) { return; }
            using var keys = new SqlDmlMemory(statement.Metrics, _definitions.StatementMemoryBudget);
            keys.Reserve(24L + 24L * length);
            var entries = new (ReadOnlyMemory<byte> Key, SqlRowId Row)[length];
            for (int i = 0; i < length; i++)
            {
                token.ThrowIfCancellationRequested();
                var row = rows[start + i];
                var bytes = PostingClusteringKey(plan.Table, row, statement);
                keys.Reserve(32L + bytes.Length);
                entries[i] = (bytes, row);
            }
            Array.Sort(entries, static (left, right) =>
            {
                int order = left.Key.Span.SequenceCompareTo(right.Key.Span);
                return order != 0 ? order : left.Row.CompareTo(right.Row);
            });
            for (int i = 0; i < length; i++) { rows[start + i] = entries[i].Row; }
        }

        // The rows with a NULL or empty shape tie. The sort keeps them in the order of the scan.
        bool ReadUnmeasured(int limit)
        {
            // A spatial filter is not true for these rows, and WHERE can refuse NULL.
            if (limit == 0 || MayUseSpatial(plan.Where, column.Ordinal, 1)) { return true; }
            foreach (var term in SqlPredicateImplication.RejectsNull(plan.Where, column.Ordinal) ? [SqlSpatialIndex.Empty] : new[] { SqlSpatialIndex.Null, SqlSpatialIndex.Empty })
            {
                int before = unmeasured.Count;
                foreach (SqlRowId reference in Postings(term))
                {
                    if (Admits(reference, measure: false)) { unmeasured.Add(reference); }
                    if (Exhausted() || !path.KeepsTies && !byMain && unmeasured.Count > 1) { return false; }
                    if (unmeasured.Count - before == limit) { break; }
                }
            }
            if (!byMain) { unmeasured.Sort(); }
            return true;
        }

        IEnumerable<ulong> Candidates(SpatialKeyRange range)
        {
            // The cells do not bound a shape that leaves the extent. Measure all of them in the first range.
            spent += nearestRangeCost;
            if (Exhausted()) { yield break; }
            // A term whose rows are gone stays in the index and costs a lookup.
            var terms = path.Posting.EnumerateTerms(SpatialInterval(range), includeEmpty: true, token);
            foreach (var term in overflowRead ? terms : terms.Prepend(SqlSpatialIndex.Overflow))
            {
                spent += nearestTermCost;
                foreach (SqlRowId reference in Postings(term))
                {
                    if (Admits(reference, measure: true)) { yield return reference.Number; }
                }
                // A search that gave up reads no more terms. Its remaining rings are empty.
                if (Exhausted()) { yield break; }
            }
            overflowRead = true;
        }

        IEnumerable<SqlRowId> Postings(IndexKey term)
        {
            var cursor = path.Posting.OpenCursor(statement.Snapshot, term);
            try
            {
                while (!Exhausted() && cursor.MoveNextAsync(token).GetAwaiter().GetResult()) { yield return new SqlRowId(cursor.CurrentEntryReference); }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
        }

        // A shape in several cells is read once.
        bool Admits(SqlRowId reference, bool measure)
        {
            token.ThrowIfCancellationRequested();
            if (work is not null) { work.Candidates++; }
            spent++;
            if (measure)
            {
                if (seen.Contains(reference)) { return false; }
                memory.Reserve(64);
                seen.Add(reference);
            }
            visited++;
            spent += nearestFetchCost;
            if (FetchPosting(plan.Source, reference, defaults, statement, token) is not { } values || !evaluator.Matches(plan.Where, values)) { return false; }
            admitted++;
            if (measure) { distance = (double)evaluator.Evaluate(key, values)!; }
            return true;
        }

        // A search that gives up is lost work, at most a quarter of the sort. The sort costs less when WHERE
        // refuses rows. The rows so far show how many it refuses.
        bool Exhausted() => 4.0 * spent > path.Rows * (path.ReadCost +
            SqlNearestPath.SortCost * (visited == 0 ? 1.0 : (double)admitted / visited));

        IEnumerable<object?[]>? GiveUp()
        {
            if (work is not null) { work.SpatialFallbacks++; }
            return null;
        }
    }
}
