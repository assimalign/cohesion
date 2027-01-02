using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal enum SqlReadStop : byte { None, Rows, Memory }

internal sealed partial class SqlPlanExecutor
{
    // The price ratio is the number of driver rows that would pay for the full alternative.
    // The cached decision has no counters, enumerators or statement values.
    internal sealed record ReadTrial : SqlReadStrategy
    {
        internal ReadTrial(SqlReadStrategy order, SqlRelationPlan other, double otherPerRow, double needed)
            : base(order)
        {
            Other = other;
            OtherPerRow = otherPerRow;
            Needed = needed;
        }

        internal SqlRelationPlan Other { get; }
        internal double OtherPerRow { get; }
        internal double Needed { get; }
    }

    internal static bool TryExceeded(double otherPerRow, double needed, long found, long read)
        => read * needed > otherPerRow * (found + 1d);

    private sealed class AbandonRead : Exception;

    private sealed record RunningRead : SqlReadStrategy
    {
        internal RunningRead(ReadTrial trial) : base(trial) { Trial = trial; }
        internal ReadTrial Trial { get; }
        internal long Found;
        internal long Read;

        internal void Check()
        {
            if ((Read & 31) == 0 && TryExceeded(Trial.OtherPerRow, Trial.Needed, Found, Read))
            { throw new AbandonRead(); }
        }

        internal IEnumerable<object?[]> Watch(IEnumerable<object?[]> rows) => new TrialRows(this, rows);
    }

    private sealed class TrialRows : IEnumerable<object?[]>
    {
        private readonly RunningRead _progress;
        private readonly IEnumerable<object?[]> _rows;

        internal TrialRows(RunningRead progress, IEnumerable<object?[]> rows)
        {
            _progress = progress;
            _rows = rows;
        }

        internal void Found() => _progress.Found++;
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        public IEnumerator<object?[]> GetEnumerator()
        {
            foreach (var row in _rows) { _progress.Read++; yield return row; _progress.Check(); }
        }
    }

    private static SqlAccessPath WithStrategy(SqlAccessPath path, SqlReadStrategy strategy) => path switch
    {
        SqlCoveredIndexPath leaf => leaf with { Seek = (SqlIndexSeekPath)WithStrategy(leaf.Seek, strategy) },
        SqlOrderedIndexPath index => index with { Strategy = strategy },
        SqlGroupedScanPath scan => scan with { Strategy = strategy },
        _ => throw new System.Diagnostics.UnreachableException(),
    };

    private static ReadTrial? TrialOf(SqlPlan plan) => (plan is SqlGroupPlan group ? group.Input : plan) switch
    {
        SqlSelectPlan scan => Strategy(scan.Access) as ReadTrial,
        SqlJoinPlan join => DriverStrategy(join) as ReadTrial,
        _ => null,
    };

    private static bool ObservableChild(SqlSubqueryBinding binding)
    {
        if (!binding.IsCorrelated) { return false; }
        if (binding.Query is not SqlRelationPlan query || !Repeatable(query, null)) { return true; }
        return query switch
        {
            SqlSelectPlan p => RetentionHasVolatileCall(p.Limit?.Expression) || RetentionHasVolatileCall(p.Offset?.Expression),
            SqlJoinPlan p => RetentionOutputIsVolatile(p) ||
                RetentionHasVolatileCall(p.Limit?.Expression) || RetentionHasVolatileCall(p.Offset?.Expression),
            _ => true,
        };
    }

    private static bool Repeatable(SqlRelationPlan input, SqlGroupPlan? group)
    {
        if (RetentionInputIsVolatile(input) || input.OutputProjections.Exists(p => RetentionHasVolatileCall(p.Value)))
        { return false; }
        if (input is SqlSelectPlan select && select.OrderBy.Exists(o => RetentionHasVolatileCall(o.Key))) { return false; }
        return group is null || !RetentionHasVolatileCall(group.Having) &&
            !group.Keys.Exists(k => RetentionHasVolatileCall(k.Value)) &&
            !group.Aggregates.Exists(a => RetentionHasVolatileCall(a.Filter) ||
                a.Arguments.Exists(RetentionHasVolatileCall) || a.OrderBy.Exists(o => RetentionHasVolatileCall(o.Key))) &&
            !group.Projections.Exists(p => RetentionHasVolatileCall(p.Value)) &&
            !group.OrderBy.Exists(o => RetentionHasVolatileCall(o.Key));
    }

    private async Task<DatabaseResult> ExecuteReadTrialAsync(SqlPlan plan, ReadTrial trial,
        SqlStatementContext statement, CancellationToken token, SqlDatabaseSession? owner)
    {
        var metrics = statement.Metrics;
        var group = plan as SqlGroupPlan;
        var input = group?.Input ?? plan;
        var work = metrics.Analysis(trial);
        bool rows = false;
        if (!metrics.Abandoned(trial))
        {
            var progress = new RunningRead(trial);
            try { return await Run(input, progress).ConfigureAwait(false); }
            catch (AbandonRead) { rows = true; }
            catch (SqlExecutionException error) when (error.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
            { }
            finally { if (work is not null) { work.Candidates += progress.Read; } }
            if (work is not null) { work.TrialStop = rows ? SqlReadStop.Rows : SqlReadStop.Memory; }
            metrics.Abandon(trial);
        }
        try
        {
            // LIMIT and OFFSET have been initialized once. Use this execution's
            // projections, including any values supplied by a cache hit.
            SqlPlan other = (input, trial.Other) switch
            {
                (SqlSelectPlan active, SqlSelectPlan scan) when active.Limit == scan.Limit &&
                    active.Offset == scan.Offset && ReferenceEquals(active.Projections, scan.Projections) => scan,
                (SqlSelectPlan active, SqlSelectPlan scan) => active with { Access = scan.Access },
                (SqlJoinPlan active, SqlJoinPlan join) when active.Limit == join.Limit &&
                    active.Offset == join.Offset && ReferenceEquals(active.Projections, join.Projections) => join,
                (SqlJoinPlan active, SqlJoinPlan join) => join with
                { Limit = active.Limit, Offset = active.Offset, Projections = active.Projections },
                _ => throw new System.Diagnostics.UnreachableException(),
            };
            metrics.ShareAnalysis(input, other);
            return await Run(other, null).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SqlExecutionException refusal &&
            refusal.Diagnostics[0].Code is SqlExecutionException.StatementMemoryBudgetCode or StorageTempException.StatementQuotaCode
                or StorageTempException.EngineQuotaCode || error is StorageTempException
                { Code: StorageTempException.StatementQuotaCode or StorageTempException.EngineQuotaCode })
        {
            // The hash or sort might need more memory than the original read.
            // Give the original plan its entire range, without the progress check.
            return await Run(input, null).ConfigureAwait(false);
        }

        async Task<DatabaseResult> Run(SqlPlan source, RunningRead? progress)
        {
            if (progress is not null)
            {
                if (source is SqlSelectPlan single)
                { source = single with { Access = WithStrategy(single.Access, progress) }; }
                else if (source is SqlJoinPlan joined)
                {
                    var inputs = joined.Inputs.CopyToArray();
                    int first = joined.FirstBinding;
                    inputs[first] = inputs[first] with { Access = WithStrategy(inputs[first].Access, progress) };
                    source = joined with { Inputs = inputs };
                }
                metrics.ShareAnalysis(input, source);
            }
            if (group is not null)
            { return await ExecuteGroupAsync(group with { Input = source }, statement, token, group, owner).ConfigureAwait(false); }
            if (source is SqlSelectPlan select)
            {
                if (_subqueryValues is { HasCorrelatedQueries: true } || select.IsDistinct && Strategy(select.Access)?.Slots is not null)
                { return await OrderedCorrelatedScanAsync(select, statement, token, owner).ConfigureAwait(false); }
                return ExecuteSelect(select, statement, token, null, select, owner);
            }
            var join = (SqlJoinPlan)source;
            if (DriverStrategy(join) is not null)
            { return await ExecuteOrderedJoinAsync(join, null, statement, token, owner).ConfigureAwait(false); }
            return CanPipelineJoinOutput(join)
                ? await ExecutePipelinedJoinAsync(join, statement, token, spillOwner: owner).ConfigureAwait(false)
                : await ExecuteJoinAsync(join, statement, token, owner).ConfigureAwait(false);
        }
    }
}
