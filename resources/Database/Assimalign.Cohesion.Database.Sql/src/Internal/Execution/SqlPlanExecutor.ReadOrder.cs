using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static double SortWork(double rows, double bound, bool small)
        => rows * Math.Log2(Math.Min(rows, bound) + 1) / (small ? 8 : 32);

    internal static bool UsesGrouping(SqlGroupPlan plan)
    {
        if (plan is SqlGroupingSetsPlan || plan.OrderBy is SqlDistinctOnOrdering) { return false; }
        if (plan.Keys.Count != 0) { return true; }
        for (int i = 0; i < plan.Aggregates.Count; i++)
        { if (plan.Aggregates[i].Call.Quantifier == SqlSetQuantifier.Distinct) { return true; } }
        return false;
    }

    private bool HasReadChoice(SqlSelectPlan scan)
        => !_catalog.DisableReadOrder &&
            scan.Access is SqlIndexSeekPath or SqlScanPath &&
            scan.Access is not (SqlOuterSeekPath or SqlKeyedRowsPath) &&
            _catalog.GetPlanningIndexes(scan.Table.ObjectId).Count != 0;

    private bool HasReadChoice(SqlJoinPlan join, SqlGroupPlan? grouping)
    {
        if (join.Tree is not null || join.Steps.Count == 0 || join.OrderBy is SqlDistinctOnOrdering ||
            _catalog.DisableReadOrder) { return false; }
        bool indexed = false;
        for (int i = 0; i < join.Bindings.Count; i++)
        {
            if (join.Bindings[i].Source.Table is not { } table || join.Bindings[i].IsTarget ||
                join.Inputs[i].Access is SqlOuterSeekPath or SqlKeyedRowsPath or SqlFullTextPath or SqlSpatialPath)
            { return false; }
            indexed |= _catalog.GetPlanningIndexes(table.ObjectId).Count != 0;
        }
        return indexed && (grouping is not null || !RetentionOutputIsVolatile(join));
    }

    // Preserve the short join paths if no possible driver offers a useful order.
    private SqlReadOrder? JoinOrder(SqlJoinPlan plan, SqlGroupPlan? grouping, bool loops)
    {
        if (!loops && grouping is null && plan.OrderBy.Count == 0 && !plan.IsDistinct ||
            !HasReadChoice(plan, grouping)) { return null; }
        var facts = new SqlReadOrder(_catalog, null, plan, plan.Where, grouping?.Projections ?? plan.Projections,
            grouping?.OrderBy ?? plan.OrderBy, plan.IsDistinct, grouping);
        if (loops) { return facts; }
        for (int i = 0; i < plan.Bindings.Count; i++)
        {
            var binding = plan.Bindings[i];
            var table = binding.Source.Table!;
            if (facts.Match(i, table, binding.Offset, null, 0, null) is not null) { return facts; }
            foreach (var index in _catalog.GetPlanningIndexes(table.ObjectId))
            {
                if (index.Posting is null && (index.Predicate is not null ||
                    facts.Match(i, table, binding.Offset, index,
                        SqlReadOrder.FindSeek(plan.Inputs[i].Access, index)?.Keys.FixedCount ?? 0, null) is not null)) { return facts; }
            }
        }
        return null;
    }

    // The join search and the single-table comparison both use tenths of a microsecond.
    // Charge only the difference between keeping a hash and comparing adjacent keys.
    private static double HashWork(double rows, int keys)
        => rows * (keys switch { 1 => 0.6, 2 => 0.9, _ => 1.2 });

    private readonly record struct ReadChoice(SqlAccessPath Path, SqlReadStrategy Strategy,
        double Work, double Groups, double Visits);

    // Include the original ranges and their implication proof. A covering scan chosen
    // at open time can be a different tree, so name the exact tree on every ordered path.
    private IEnumerable<ReadChoice> ReadChoices(SqlReadOrder order, int driver, SqlRelationSource source,
        int offset, SqlAccessPath original, SqlAccessPath chosen, double size, double rows, double work,
        Cardinalities known, SqlStatementContext statement, double cache, CancellationToken token,
        HashSet<int>? leading = null)
    {
        var table = source.Table!;
        if (chosen is SqlScanPath scan && order.Match(driver, table, offset, null, 0, null) is { } identity)
        {
            yield return new(new SqlGroupedScanPath(identity) { Cost = scan.Cost }, identity, work,
                identity.Slots is { Length: 0 } ? 1 : rows, rows);
        }
        var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (index.Posting is not null) { continue; }
            var seek = SqlReadOrder.FindSeek(chosen, index) ?? SqlReadOrder.FindSeek(original, index);
            string? proof = seek switch
            {
                SqlPartialIndexSeekPath partial => partial.Proof,
                SqlOrderedIndexPath ordered => ordered.Proof,
                _ => null,
            };
            if (index.Predicate is not null && proof is null) { continue; }
            var predicate = proof is null ? null : _definitions.GetIndexPredicate(table, index, token);
            var strategy = order.Match(driver, table, offset, index, seek?.Keys.FixedCount ?? 0, predicate);
            bool loopOnly = strategy is null;
            if (loopOnly)
            {
                if (leading is null) { continue; }
                int column = order.Leading(table, offset, index);
                if (!leading.Contains(column) && !leading.Contains(-column)) { continue; }
                strategy = new(null, null, false, !leading.Contains(column), 0);
            }
            else if (!strategy!.SortRemoved && leading is not null)
            {
                int column = order.Leading(table, offset, index);
                if (!leading.Contains(column) && leading.Contains(-column)) { strategy = strategy with { Reverse = true }; }
            }
            var path = new SqlOrderedIndexPath(index, seek?.Keys ?? SqlKeySet.All, strategy!.Reverse, proof)
            { Strategy = loopOnly ? null : strategy, Cost = seek?.Cost };
            bool covered = Cover(source, index, token, out _) is not null;
            double visits = path.Keys.IsAll && proof is null ? size
                : seek?.Cost?.Estimate?.Count ?? EstimateEntries(table, path, token);
            bool estimateGroups = strategy.Prefix > 0 && !(index.IsUnique && strategy.Prefix == index.ColumnNames.Count);
            var price = RangeWork(table, path, visits, covered, statement, token, cache,
                estimateGroups ? strategy.Prefix : 0, known);
            if (price.Misses is not null) { path = path with { Cost = price.Evidence(path.Cost?.Estimate) }; }
            double read = price.Work;
            if (ReferenceEquals(chosen, seek)) { read = work; }
            double groups = strategy.Slots is { Length: 0 } ? 1 : rows;
            if (price.GroupRows > 0) { groups = Math.Max(1, rows / price.GroupRows); }
            else if (estimateGroups &&
                SampleKeys(table, index, size, known, token) is { } sample &&
                GroupRows(index, sample, strategy.Prefix) is > 0 and var perGroup)
            { groups = Math.Max(1, rows / perGroup); }
            yield return new(path, strategy, read, groups, visits);
        }
    }

    private bool Uncounted(SqlSelectPlan scan, SqlAccessPath path, CancellationToken token,
        SqlIndexSeekPath? counted = null)
    {
        if (scan.Where is null) { return false; }
        if (path is not SqlIndexSeekPath seek) { return true; }
        foreach (var term in SqlPredicateImplication.Conjuncts(scan.Where))
        {
            if (HasRetentionSubquery(term)) { return true; }
            int ordinal = ComparedColumn(term);
            if (ordinal >= 0 && (seek.Keys.Covers(seek.Index, scan.Table.Columns[ordinal].Name) ||
                counted?.Keys.Covers(counted.Index, scan.Table.Columns[ordinal].Name) == true)) { continue; }
            if (seek.Index.Predicate is null ||
                _definitions.GetIndexPredicate(scan.Table, seek.Index, token) is not { } predicate ||
                SqlPredicateImplication.Prove(term, [predicate], cancellationToken: token) is null)
            { return true; }
        }
        return false;
    }

    private SqlSelectPlan ChooseGroupRead(SqlSelectPlan original, SqlSelectPlan scan, SqlGroupPlan? group,
        SqlStatementContext statement, CancellationToken token)
    {
        if (!HasReadChoice(scan) || scan.OrderBy is SqlDistinctOnOrdering) { return scan; }
        // A few rows from a selective range cost less than a comparison of the ways to read them.
        bool few = scan.Access is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: <= 16 },
            Keys.IsAll: false, Keys.FixedCount: > 0, Index.Predicate: null };
        if (few && (scan.Access is not SqlOrderedIndexPath || scan.Limit is null)) { return scan; }
        var order = group?.OrderBy ?? scan.OrderBy;
        var facts = new SqlReadOrder(_catalog, scan.Table, null, scan.Where,
            group?.Projections ?? scan.Projections, order, scan.IsDistinct, group, original.Access);
        if (few)
        {
            // LIMIT ends this read before its last row only when equal rows are adjacent.
            var ordered = (SqlOrderedIndexPath)scan.Access;
            return facts.Match(0, scan.Table, 0, ordered.Index, ordered.Keys.FixedCount, null) is { Slots: not null, SortRemoved: true } adjacent
                ? scan with { Access = ordered with { Reverse = adjacent.Reverse, Strategy = adjacent } } : scan;
        }
        int keys = group?.Keys.Count ?? scan.Projections.Count;
        double size = TableSize(scan.Table, (scan.Access as SqlScanPath)?.Cost?.Estimate);
        var scanPrice = ScanWork(scan.Table, size, CachePages, scan.Source, token);
        double rows = size, work = scanPrice.Work;
        if (scan.Access is SqlScanPath heap && scanPrice.Misses is not null)
        { scan = scan with { Access = heap with { Cost = scanPrice.Evidence(heap.Cost?.Estimate) } }; }
        if (scan.Access is SqlIndexSeekPath seek)
        {
            rows = seek.Cost?.Estimate?.Count ?? EstimateEntries(scan.Table, seek, token);
            work = RangeWork(scan.Table, seek, rows, Cover(scan.Source, seek.Index, token, out _) is not null,
                statement, token, CachePages).Work;
        }
        double bound = CostCount(group?.Limit ?? scan.Limit, double.PositiveInfinity) +
            CostCount(group?.Offset ?? scan.Offset, 0);
        bool sort = order.Count != 0 && scan.Access is not SqlOrderedIndexPath;
        double best = work + HashWork(rows, keys);
        var result = scan;
        double fullPrice = best;
        var full = scan;
        double perRow = 0;
        bool uncertain = false;
        bool protectBuffer = group is not null && group.Aggregates.Exists(a => a.IsBuffered) &&
            rows * 128 > _definitions.StatementMemoryBudget;
        if (protectBuffer) { fullPrice = best = double.PositiveInfinity; }
        foreach (var candidate in ReadChoices(facts, 0, scan.Source, 0, original.Access, scan.Access,
            size, rows, work, new(), statement, CachePages, token))
        {
            var strategy = candidate.Strategy;
            if (strategy.Slots is null) { continue; }
            bool needsSort = order.Count != 0 && !strategy.SortRemoved;
            if (needsSort && (group?.Projections ?? scan.Projections).Exists(p => RetentionHasVolatileCall(p.Value)))
            { continue; }
            double fraction = needsSort || keys == 0 || group is { IsDistinct: true } ? 1 :
                Math.Min(1, bound / Math.Max(1, candidate.Groups));
            bool unknown = fraction < 1 && (group?.Having is not null || Uncounted(scan, candidate.Path, token,
                scan.Access is SqlIndexSeekPath { Cost.Estimate.IsComplete: true } counted ? counted : null));
            if (unknown && !Repeatable(scan, group)) { fraction = 1; }
            double fullCost = candidate.Work;
            double adjustment = 0;
            if (needsSort != sort)
            {
                double saving = SortWork(candidate.Groups, bound, size <= 512) * SqlLinearJoinSearch.ScanCost;
                adjustment = needsSort ? saving : -saving;
            }
            // An adjacent aggregate argument saves another hash independently.
            if (strategy.Adjacent is { } adjacent)
            { foreach (bool matches in adjacent) { if (matches) { fullCost -= HashWork(rows, 1); } } }
            if (fullCost + adjustment <= fullPrice)
            {
                fullPrice = fullCost + adjustment;
                full = scan with { Access = candidate.Path };
            }
            // Without a page a large hash can be the sole reason for a refusal.
            // In that case retain the adjacent path that needs only one group.
            if (!double.IsFinite(bound) && ReferenceEquals(result, scan) &&
                candidate.Groups * 128 > _definitions.StatementMemoryBudget &&
                !needsSort)
            { best = double.PositiveInfinity; }
            double cost = fullCost * fraction + adjustment;
            if (cost <= best)
            {
                best = cost;
                result = scan with { Access = candidate.Path };
                perRow = candidate.Work / Math.Max(1, candidate.Visits);
                uncertain = unknown;
            }
        }
        if (!uncertain || ReferenceEquals(result.Access, full.Access) || perRow <= 0) { return result; }
        var strategyToTry = Strategy(result.Access)!;
        var trial = new ReadTrial(strategyToTry, full, Math.Max(1, fullPrice) / perRow, bound);
        return result with { Access = WithStrategy(result.Access, trial) };
    }
}
