using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    internal static SqlReadStrategy? Strategy(SqlAccessPath access) => access switch
    {
        SqlGroupedScanPath scan => scan.Strategy,
        SqlOrderedIndexPath index => index.Strategy,
        SqlCoveredIndexPath covered => Strategy(covered.Seek),
        _ => null,
    };

    internal static SqlReadStrategy? DriverStrategy(SqlJoinPlan join)
        => join.Inputs.Count == 0 ? null : Strategy(join.Inputs[join.FirstBinding].Access);

    // This copy belongs to a single enumeration. A cached plan never holds mutable
    // state. Only a driver which actually opens the chosen tree can claim its order.
    private sealed record OpenDriver(SqlJoinPlan Owner, SqlJoinInput Input)
        : SqlJoinInput(Input.Access, Input.Filter)
    {
        internal bool Used { get; set; }
        internal IAsyncEnumerator<object?[]>? Rows { get; set; }
        internal bool Found { get; set; }

        internal async IAsyncEnumerable<object?[]> RemainingAsync()
        {
            if (!Found) { yield break; }
            do { yield return Rows!.Current; } while (await Rows.MoveNextAsync().ConfigureAwait(false));
        }
    }

    private async Task<DatabaseResult> ExecuteOrderedJoinAsync(SqlJoinPlan join, SqlGroupPlan? group,
        SqlStatementContext statement, CancellationToken token, SqlDatabaseSession? owner)
    {
        var strategy = DriverStrategy(join)!;
        // Only stored flat joins reach this point. Acquire their locks before
        // resolving the actual indexes and use the same read through a restart.
        await PrepareJoinInputsAsync(join, statement, token).ConfigureAwait(false);
        var inputs = join.Inputs.CopyToArray();
        var start = new OpenDriver(join, inputs[join.FirstBinding]);
        inputs[join.FirstBinding] = start;
        var opening = join with { Inputs = inputs };
        var shared = new bool[join.Columns.Count];
        await using var rows = EnumerateJoinRowsAsync(strategy.SortRemoved ? opening with { OrderBy = [] } : opening,
            statement, shared, token, null,
            streamRoot: true, spillOwner: owner).GetAsyncEnumerator(token);
        long pairs = statement.Metrics.JoinCandidatePairs;
        start.Found = (group?.Limit ?? join.Limit)?.Count != 0 &&
            await rows.MoveNextAsync().ConfigureAwait(false);
        if (group is not null && statement.Metrics.Analysis(join) is { } work)
        { work.Candidates += statement.Metrics.JoinCandidatePairs - pairs; }
        start.Rows = rows;
        if (!start.Used && start.Found)
        {
            // The fallback owns the first row too. Its WHERE and projection
            // have not run yet. Neither the join nor the predicates run twice.
            if (group is not null)
            { return await ExecutePipelinedGroupAsync(group with { Input = opening }, statement, token, owner).ConfigureAwait(false); }
            return CanPipelineJoinOutput(join)
                ? await ExecutePipelinedJoinAsync(opening, statement, token, spillOwner: owner).ConfigureAwait(false)
                : await ExecuteJoinAsync(opening, statement, token, owner).ConfigureAwait(false);
        }
        if (group is not null)
        {
            return await ExecuteOrderedGroupAsync(group, strategy, null, start.RemainingAsync(),
                statement, token, owner).ConfigureAwait(false);
        }
        var evaluator = ExecutionEvaluator(_subqueryValues, token, shared);
        if (join.IsDistinct && strategy.Slots is not null)
        {
            return await OrderedDistinctAsync(null, start.RemainingAsync(), strategy, join.Projections,
                join.Where, join.OrderBy, join.Limit, join.Offset, evaluator, statement, token, owner).ConfigureAwait(false);
        }
        var ordered = opening with { OrderBy = [] };
        if (_definitions.ForceSelectRetentionBasePath)
        { return await ExecuteJoinAsync(ordered, statement, token, owner).ConfigureAwait(false); }
        return await ProjectJoinRowsAsync(ordered, statement, shared, null, evaluator,
            token, null, owner).ConfigureAwait(false);
    }

    private IEnumerable<object?[]>? OpenOrderedScan(SqlSelectPlan scan, SqlStatementContext statement, CancellationToken token)
    {
        if (scan.Access is SqlGroupedScanPath grouped)
        {
            var rows = RowValues(EnumerateRows(scan.Source, scan.Access, statement, token));
            return grouped.Strategy is RunningRead active ? active.Watch(rows) : rows;
        }
        if ((scan.Access is SqlCoveredIndexPath covered ? covered.Seek : scan.Access) is not SqlOrderedIndexPath path ||
            !TryResolveOrderedTree(scan, path, statement, out var tree)) { return null; }
        var selected = RowValues(scan.Access is SqlCoveredIndexPath leaf ? ReadCoveredAccess(scan.Source, leaf, statement, token)
            : SeekRows(scan.Source, path, tree, statement, token));
        return path.Strategy is RunningRead progress ? progress.Watch(selected) : selected;
    }

    private Task<DatabaseResult> OrderedCorrelatedScanAsync(SqlSelectPlan scan,
        SqlStatementContext statement, CancellationToken token, SqlDatabaseSession? owner)
    {
        var rows = OpenOrderedScan(scan, statement, token);
        if (rows is not null && scan.IsDistinct && Strategy(scan.Access) is { Slots: not null } strategy)
        {
            return OrderedDistinctAsync(rows, null, strategy, scan.Projections, scan.Where, scan.OrderBy,
                scan.Limit, scan.Offset, ExecutionEvaluator(_subqueryValues, token), statement, token, owner);
        }
        if (_subqueryValues is not { HasCorrelatedQueries: true })
        { return Task.FromResult(ExecuteSelect(scan, statement, token, null, scan, owner)); }
        if (rows is null && FrameFilter(scan, statement) is { Complete: true } filter)
        {
            var filtered = FilteredRows(scan, filter, ExecutionEvaluator(_subqueryValues, token), statement, token);
            return ExecuteCorrelatedSelectAsync(filtered, scan.Projections, null, scan.OrderBy,
                scan.Limit, scan.Offset, scan.IsDistinct, statement, token);
        }
        return ExecuteCorrelatedSelectAsync(rows ?? RowValues(EnumerateRows(scan.Source, scan.Access, statement, token)),
            scan.Projections, scan.Where, rows is null ? scan.OrderBy : [], scan.Limit, scan.Offset,
            scan.IsDistinct, statement, token);
    }

    private async Task<DatabaseResult> OrderedDistinctAsync(IEnumerable<object?[]>? stored, IAsyncEnumerable<object?[]>? joined,
        SqlReadStrategy strategy, IReadOnlyList<SqlProjection> projections, SqlBoundExpression? where,
        IReadOnlyList<SqlBoundOrdering> ordering, SqlRowCount? limit, SqlRowCount? offset,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken token, SqlDatabaseSession? owner)
    {
        using var scan = stored?.GetEnumerator();
        await using var join = joined?.GetAsyncEnumerator(token);
        if (strategy.SortRemoved) { ordering = []; }
        using var collector = new SqlRowCollector(ordering, _subqueryValues, limit, offset, token,
            statement.Metrics, SelectBufferBudget, output: SqlWindowMemory.TakeOutput(_metrics, projections));
        var slots = strategy.Slots!;
        var collations = new Collation[slots.Length];
        var columns = strategy.ReadColumns!;
        for (int i = 0; i < slots.Length; i++)
        {
            var projection = projections[slots[i]];
            collations[i] = projection.Collation.Resolve(_subqueryValues);
        }
        object?[]? previous = null;
        SqlSelectMemory memory = default;
        try
        {
            while (!collector.IsComplete && (scan?.MoveNext() ?? await join!.MoveNextAsync().ConfigureAwait(false)))
            {
                token.ThrowIfCancellationRequested();
                var row = scan?.Current ?? join!.Current;
                if (PreparesSubqueries) { await PrepareSubqueriesAsync(where, row, statement, token).ConfigureAwait(false); }
                if (!evaluator.Matches(where, row)) { continue; }
                if (previous is not null && SameKey(previous, row, slots, columns, collations)) { continue; }
                ReleaseSelectMemory(ref memory);
                previous = ProjectRow(row, projections, evaluator, token);
                RetainSelectRow(ref memory, previous);
                object?[] keys = [];
                if (ordering.Count != 0)
                {
                    keys = new object?[ordering.Count];
                    var frame = new object?[row.Length + previous.Length];
                    row.CopyTo(frame, 0);
                    previous.CopyTo(frame, row.Length);
                    for (int i = 0; i < keys.Length; i++) { keys[i] = evaluator.Evaluate(ordering[i].Key, frame); }
                }
                collector.Add(previous, keys, owner);
                if (strategy is RunningRead progress) { progress.Found++; }
            }
            ReleaseSelectMemory(ref memory);
            return FinishCollected(collector, projections, limit, offset, false, evaluator, token);
        }
        finally { ReleaseSelectMemory(ref memory); }
    }

    private static bool SameKey(object?[] previous, object?[] row, int[] slots, int[] columns, Collation[] collations)
    {
        for (int i = 0; i < slots.Length; i++)
        {
            object? before = previous[slots[i]], current = row[columns[i]];
            if (before is long id && current is long next) { if (id != next) { return false; } }
            else if (before is int number && current is int value) { if (number != value) { return false; } }
            else if (!GroupKeyComparer.EqualCell(before, SqlLargeValue.Read(current), collations[i])) { return false; }
        }
        return true;
    }
}
