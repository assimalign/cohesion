using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private static async Task<DatabaseResult> PreserveWindowRefusalAsync(Task<DatabaseResult> execution, SqlExecutionException refusal, SqlStatementMetrics metrics)
    {
        try { return await execution.ConfigureAwait(false); }
        catch (SqlExecutionException failure) when (!ReferenceEquals(failure, refusal) && SqlWindowInputSpool.IsMemoryRefusal(failure))
        {
            if (SqlOperatorSpillRefusal.RowFailure(metrics, failure) is { } rowFailure) { throw rowFailure; }
            refusal.Data[nameof(SqlWindowInputSpool)] = failure; ExceptionDispatchInfo.Throw(refusal); throw;
        }
        catch (StorageTempException failure) when (failure.Code is StorageTempException.EngineQuotaCode or
            StorageTempException.StatementQuotaCode or StorageTempException.FreeSpaceCode)
        {
            if (SqlOperatorSpillRefusal.RowFailure(metrics, failure) is { } rowFailure) { throw rowFailure; }
            refusal.Data[nameof(SqlWindowInputSpool)] = failure; ExceptionDispatchInfo.Throw(refusal); throw;
        }
    }

    private async Task<DatabaseResult> SpillWindowStageAsync(SqlWindowInputSpool source,
        SqlWindowAggregatePlan spilledPlan, long pendingBefore, int augmentedWidth, SqlDatabaseSession? owner,
        SqlStatementContext statement, CancellationToken cancellationToken, SqlWindowMemory memory,
        SqlExpressionEvaluator evaluator, List<object?[]> rows,
        Dictionary<SqlWindowFrameBinding, (object Start, object End)> frameOffsets,
        Func<int, int, SqlWindowGroup, Action<long>, Task> computePartition,
        Func<SqlBoundExpression?, SqlWindowFrameMode, Task<object>> frameOffset,
        Action<WindowPartitionOrder, object?[][]?, Collation[]?> bindPartition)
    {
        Collation[] collations = [];
        ResetMemory(spilledPlan);
        // Input-built independent vectors still belong to the root frame. Transfer
        // them once before any sort; later resets leave that plain reservation live.
        AdmitWindowSubqueryMemory(pendingBefore, statement, cancellationToken);
        if (_subqueryValues is not null) { SqlRowCollector.ObserveBuffer?.Invoke("window-reset", _subqueryValues); }
        using var prepared = new SqlWindowInputSpool(statement.Metrics, _definitions.StatementMemoryBudget, owner!, cancellationToken);
        long ordinal = 0;
        foreach (var raw in source.Read(cancellationToken))
        {
            if (raw.Length != spilledPlan.InputWidth)
            { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
            var record = new object?[1 + augmentedWidth]; record[0] = ordinal++;
            raw.CopyTo(record, 1); prepared.Append(record, cancellationToken);
        }
        prepared.Seal(cancellationToken); source.Dispose();
        SqlWindowInputSpool current = prepared;
        (SqlSpillLifetime Session, StorageTempStatement Statement)? attachment = null;
        int savedKeyCount = 0;
        SqlBoundOrdering[] ordering = [];
        try
        {
            for (int index = 0; index < spilledPlan.Groups.Count; index++)
            {
                var group = spilledPlan.Groups[index];
                ResetStage();
                if (statement.Metrics.Analysis(group) is { } work) { work.Candidates += current.Count; }
                if (!group.SortShared)
                {
                    long bytes = 256L + 64L * (group.Partition.Count + group.Ordering.Count);
                    if (bytes > statement.Metrics.AvailableWithSeenWorkspace(_definitions.StatementMemoryBudget, bytes))
                    { throw SqlExecutionException.StatementMemoryBudget(_definitions.StatementMemoryBudget); }
                    ordering = group.Partition.Concat(group.Ordering).ToArray();
                }
                int discard = 0;
                if (!group.SortShared || spilledPlan.Input is not SqlGroupPlan)
                {
                    current = await SortWindowSpoolAsync(current, augmentedWidth, savedKeyCount, ordering,
                        !group.SortShared, group, statement, evaluator, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    int keep = group.Partition.Count + group.Ordering.Count;
                    discard = ordering.Length - keep;
                    Array.Resize(ref ordering, keep);
                }
                savedKeyCount = ordering.Length;
                collations = ordering.Select(key => key.Collation.Resolve(_subqueryValues)).ToArray();
                if (!group.SortShared && statement.Metrics.Analysis(group.Functions) is { } sortWork) { sortWork.Candidates++; }
                for (int passIndex = 0; passIndex < group.PassCount; passIndex++)
                {
                    var pass = group.Pass(passIndex);
                    if (current.Count > 0)
                    {
                        foreach (var function in pass.Functions)
                        {
                            if (function.Frame is not { } frame || frameOffsets.ContainsKey(frame)) { continue; }
                            memory.Reserve(128);
                            var offsets = (await frameOffset(frame.StartOffset, frame.Syntax.Mode).ConfigureAwait(false),
                                await frameOffset(frame.EndOffset, frame.Syntax.Mode).ConfigureAwait(false));
                            memory.RetainValue(offsets.Item1); memory.RetainValue(offsets.Item2); frameOffsets.Add(frame, offsets);
                        }
                    }
                    using var ordered = current;
                    current = new SqlWindowInputSpool(statement.Metrics, _definitions.StatementMemoryBudget, owner!, cancellationToken);
                    var input = ordered.Read(cancellationToken);
                    if (passIndex == 0 && discard > 0) { input = PrefixRows(input, discard); }
                    using (var reader = input.GetEnumerator())
                    {
                        bool more = reader.MoveNext();
                        while (more) { more = await ProcessPartitionAsync(pass, reader, current).ConfigureAwait(false); }
                    }
                    ResetStage(); current.Seal(cancellationToken, releaseWriter: spilledPlan.Input is SqlGroupPlan);
                    SqlRowCollector.ObserveSpill?.Invoke("window-output");
                }
                // A grouped successor can consume the completed pass in key order.
                // Restore encounter order once, before new keys or the final projection.
                var next = index + 1 < spilledPlan.Groups.Count ? spilledPlan.Groups[index + 1] : null;
                if (spilledPlan.Input is not SqlGroupPlan || next is not { SortShared: true } || next.OrderPeersByOrdinal)
                {
                    current = await SortWindowSpoolAsync(current, augmentedWidth, savedKeyCount, null, false,
                        group, statement, evaluator, cancellationToken, next?.OrderPeersByOrdinal == true
                            ? (a, b) => SamePartition(a, b, next.Partition.Count + next.Ordering.Count) : null).ConfigureAwait(false);
                }
            }
            memory.Dispose();
            var result = MaterializeSelect(OutputRows(), spilledPlan.Projections, spilledPlan.OrderBy, spilledPlan.Limit, spilledPlan.Offset,
                spilledPlan.IsDistinct, evaluator, spilledPlan.OrderByProjections, cancellationToken, spillOwner: owner);
            if (statement.Metrics.IsAnalyzing && result is SqlMaterializedResultSet)
            { SqlWindowSpillMetrics.MarkMaterializedOutput(statement.Metrics, spilledPlan); }
            AdmitWindowSubqueryMemory(pendingBefore, statement, cancellationToken);
            return result;
        }
        finally
        {
            try { bindPartition(WindowPartitionOrder.Empty, null, null); current.Dispose(); }
            finally
            {
                if (attachment is { } registered) { registered.Session.DetachStatement(registered.Statement); }
            }
        }

        // Drop the longer ordering's suffix before admitting a partition, just as
        // a separate shorter sort would. The ordinal and augmented row stay intact.
        IEnumerable<object?[]> PrefixRows(IEnumerable<object?[]> input, int discard)
        {
            foreach (var sourceRow in input)
            {
                if (sourceRow.Length != 1 + savedKeyCount + discard + augmentedWidth)
                { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
                var record = new object?[sourceRow.Length - discard];
                Array.Copy(sourceRow, record, 1 + savedKeyCount);
                Array.Copy(sourceRow, 1 + savedKeyCount + discard, record, 1 + savedKeyCount, augmentedWidth);
                yield return record;
            }
        }

        async Task<bool> ProcessPartitionAsync(SqlWindowGroup group, IEnumerator<object?[]> reader, SqlWindowInputSpool output)
        {
            ResetStage();
            var partitionKeys = new List<object?[]>();
            var ordinals = new List<long>();
            object?[] first = reader.Current;
            SqlWindowPartitionSpool? partition = null;
            bool more;
            try
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var record = reader.Current;
                    if (record.Length != 1 + savedKeyCount + augmentedWidth || record[0] is not long ordinal)
                    { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
                    if (partition is null)
                    {
                        var row = record[(1 + savedKeyCount)..];
                        var key = record[1..(1 + savedKeyCount)];
                        try
                        {
                            memory.Reserve(48); // key/ordinal list capacity and growth
                            memory.Retain(row); memory.Retain(key);
                            rows.Add(row); partitionKeys.Add(key); ordinals.Add(ordinal);
                        }
                        catch (SqlExecutionException failure) when (ValueSpillMode == SqlValueSpillMode.ValueRunsAndIndexedPartitions &&
                            SqlWindowInputSpool.IsMemoryRefusal(failure))
                        { DrainPartition(); }
                    }
                    if (partition is not null)
                    {
                        partition.Append(record);
                        SqlRowCollector.ObserveBuffer?.Invoke("window-partition-append", record);
                    }
                    more = reader.MoveNext();
                }
                while (more && SamePartition(first, reader.Current, group.Partition.Count));
                first = [];

                if (partition is null)
                {
                    // An admissible input may still run out of space for peers, aggregate
                    // transitions or output cells. Save only counters for this partition.
                    long visits = statement.Metrics.WindowFrameWorkVisits;
                    var counters = statement.Metrics.IsAnalyzing ? group.Functions.Select(function =>
                    {
                        var work = statement.Metrics.Analysis(function)!;
                        return (work, work.Candidates, work.WindowTransitions, work.WindowInverseTransitions, work.WindowBoundaryVisits);
                    }).ToArray() : null;
                    bool evaluationStarted = false;
                    try
                    {
                        memory.Reserve(152L + 12L * rows.Count);
                        bindPartition(new WindowPartitionOrder(Enumerable.Range(0, rows.Count).ToArray()), partitionKeys.ToArray(), collations);
                        long scratch = 768L + group.Functions.Count * 128L;
                        memory.Reserve(scratch); memory.BeginPartition();
                        try
                        {
                            await computePartition(0, rows.Count, group, bytes =>
                            {
                                memory.Reserve(bytes); scratch += bytes;
                                evaluationStarted = true;
                            }).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (_subqueryValues is { HasCorrelatedQueries: true } frame) { frame.BeginRow([], RecursiveState?.Memory); }
                            memory.EndPartition(); memory.Release(scratch);
                        }
                    }
                    catch (SqlExecutionException failure) when (ValueSpillMode == SqlValueSpillMode.ValueRunsAndIndexedPartitions &&
                        SqlWindowInputSpool.IsMemoryRefusal(failure) && (!evaluationStarted || CanRestartWindowPartition(group)))
                    {
                        statement.Metrics.RestoreWindowFrameWorkVisits(visits);
                        if (counters is not null)
                        {
                            foreach (var saved in counters)
                            {
                                saved.work.Candidates = saved.Candidates;
                                saved.work.WindowTransitions = saved.WindowTransitions;
                                saved.work.WindowInverseTransitions = saved.WindowInverseTransitions;
                                saved.work.WindowBoundaryVisits = saved.WindowBoundaryVisits;
                            }
                        }
                        DrainPartition();
                    }
                }
                if (partition is null)
                {
                    for (int i = 0; i < rows.Count; i++) { output.Append(Record(i), cancellationToken); }
                    SqlRowCollector.ObserveBuffer?.Invoke("window-partition", rows);
                }
                else
                {
                    partition.Seal();
                    SqlRowCollector.ObserveSpill?.Invoke("window-partition-sealed");
                    using var disk = new SpilledWindowPartition(partition, output, collations, group, cancellationToken);
                    bindPartition(new WindowPartitionOrder(disk), null, collations);
                    long scratch = 768L + group.Functions.Count * 128L;
                    memory.Reserve(scratch); memory.BeginPartition();
                    try
                    {
                        await computePartition(0, partition.Count, group, bytes => { memory.Reserve(bytes); scratch += bytes; }).ConfigureAwait(false);
                        SqlWindowSpillMetrics.Record(statement.Metrics, group.Stage ?? group, output.Statement, partition.RunsCreated, partition.MergePasses);
                    }
                    finally
                    {
                        if (_subqueryValues is { HasCorrelatedQueries: true } frame) { frame.BeginRow([], RecursiveState?.Memory); }
                        memory.EndPartition(); memory.Release(scratch);
                    }
                }
                return more;
            }
            finally
            {
                partition?.Dispose();
                ClearRows();
            }

            object?[] Record(int i)
            {
                var record = new object?[1 + savedKeyCount + augmentedWidth]; record[0] = ordinals[i];
                partitionKeys[i].CopyTo(record, 1); rows[i].CopyTo(record, 1 + savedKeyCount);
                return record;
            }

            void DrainPartition()
            {
                bindPartition(WindowPartitionOrder.Empty, null, null);
                ResetStage();
                var temp = output.Statement;
                attachment ??= (SqlSpillLifetime.AttachStatement(owner!, temp), temp);
                partition = new SqlWindowPartitionSpool(temp, statement.Metrics, _definitions.StatementMemoryBudget, cancellationToken);
                for (int i = 0; i < rows.Count; i++)
                {
                    // Preserve preceding groups' slots; discard any partial results from
                    // the restartable evaluation of this group.
                    foreach (var function in group.Functions) { rows[i][function.Ordinal] = null; }
                    var record = Record(i);
                    partition.Append(record);
                    SqlRowCollector.ObserveBuffer?.Invoke("window-partition-drain", record);
                    rows[i] = []; partitionKeys[i] = [];
                }
                ClearRows();
            }

            void ClearRows()
            {
                bindPartition(WindowPartitionOrder.Empty, null, null);
                rows.Clear(); rows.Capacity = 0;
                partitionKeys.Clear(); partitionKeys.Capacity = 0;
                ordinals.Clear(); ordinals.Capacity = 0;
            }
        }

        void ResetStage()
        {
            ResetMemory(spilledPlan); memory.Reserve(24L + 8L * ordering.Length);
        }

        IEnumerable<object?[]> OutputRows()
        {
            foreach (var record in current.Read(cancellationToken)) { yield return record[(1 + savedKeyCount)..]; }
        }
        bool SamePartition(object?[] left, object?[] right, int length)
        {
            for (int k = 0; k < length; k++)
            {
                var a = left[1 + k]; var b = right[1 + k];
                if (a is null ? b is not null : b is null || SqlValueComparer.Compare(a, b, collations![k]) != 0) { return false; }
            }
            return true;
        }
        void ResetMemory(SqlWindowAggregatePlan retainedPlan)
        {
            memory.Reset();
            if (_subqueryValues is { MemoryMetrics: null } subqueries)
            { foreach (var values in subqueries.StatementValues.Values) { memory.AdoptResult(values); } }
            if (_materializedRelations is { Reserved: 0 } relations)
            { foreach (var relation in relations.Values) { foreach (var row in relation) { memory.AdoptResult(row); } } }
            memory.Reserve(128L + 96L * (retainedPlan.InputWidth + retainedPlan.Projections.Count) + 64L * retainedPlan.OrderBy.Count);
            foreach (var offsets in frameOffsets.Values)
            { memory.Reserve(128); memory.RetainValue(offsets.Start); memory.RetainValue(offsets.End); }
        }
    }
}
