using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private bool CanSpillWindow(SqlWindowAggregatePlan plan)
    {
        for (int i = 0; i < plan.Groups.Count; i++)
        {
            var group = plan.Groups[i];
            // An empty PARTITION BY key makes every row part of one partition.
            // Only statements eligible for indexed partitions can extend the batch 6 owner here.
            if (group.Partition.Count == 0 && ValueSpillMode != SqlValueSpillMode.ValueRunsAndIndexedPartitions) { return false; }
            for (int k = 0; k < group.Partition.Count; k++) { if (!group.Partition[k].Collation.IsFixed) { return false; } }
            for (int k = 0; k < group.Ordering.Count; k++) { if (!group.Ordering[k].Collation.IsFixed) { return false; } }
        }
        return CanSpillValues;
    }

    private static bool CanRestartWindow(SqlWindowAggregatePlan plan) => plan.Groups.TrueForAll(CanRestartWindowGroup);

    private static bool CanRestartWindowOutput(SqlWindowAggregatePlan plan)
        => plan.Projections.TrueForAll(projection => !WindowRestartSensitive(projection.Value))
            && plan.OrderBy.TrueForAll(key => !WindowRestartSensitive(key.Key));

    internal static bool CanRestartWindowGroup(SqlWindowGroup group)
        => !group.HasVolatileKey && CanRestartWindowPartition(group) && group.Functions.TrueForAll(function =>
            function.Frame is not { } frame || !WindowRestartSensitive(frame.StartOffset) && !WindowRestartSensitive(frame.EndOffset));

    // Partition and order keys and frame offsets are already saved when a partition drains.
    private static bool CanRestartWindowPartition(SqlWindowGroup group)
        => group.Functions.TrueForAll(function => function.Arguments.TrueForAll(argument => !WindowRestartSensitive(argument))
            && (function.Aggregate is not { } aggregate || SqlStandardLibrary.Contains(aggregate.Function)
                && !WindowRestartSensitive(aggregate.Filter) && aggregate.OrderBy.TrueForAll(key => !WindowRestartSensitive(key.Key))));

    // Extra handoff space is fixed, independent of input/partition count. It covers
    // one writer page, encoding/decoding overlap and sort-key/record construction.
    internal const long WindowSpillScratchBytes = 131072;

    private async Task<SqlWindowInputSpool> SortWindowSpoolAsync(SqlWindowInputSpool input, int width, int oldKeyCount,
        IReadOnlyList<SqlBoundOrdering>? ordering, bool evaluateKeys, SqlWindowGroup group, SqlStatementContext statement,
        SqlExpressionEvaluator evaluator, CancellationToken token, Func<object?[], object?[], bool>? samePeer = null)
    {
        long budget = _definitions.StatementMemoryBudget;
        long metadata = 256L + 64L * (ordering?.Count ?? 0);
        long grant = Math.Min(int.MaxValue, statement.Metrics.AvailableWithSeenWorkspace(budget) - input.ReadBytes - 32768 - metadata);
        int capacity = SqlTempSort.Bound(grant, 2);
        int bound = Math.Min(SqlTempRowCodec.InitialBufferBytes, capacity);
        if (grant < 65536 || bound < 16) { throw SqlExecutionException.StatementMemoryBudget(budget); }
        long maximumDecoded = 0;
        statement.Metrics.ReservePlainSelectMemory(grant + metadata, budget);
        StorageTempSortReader? reader = null;
        StorageTempSorter? sorter = null;
        Exception? sortFailure = null;
        try
        {
            var columns = ordering?.MapToArray(key => new SqlTempSortKeyCodec.Column(key.IsDescending, key.NullsFirst,
                key.Collation.Resolve(_subqueryValues))) ?? [];
            var families = new byte[columns.Length];
            // Append copies the key into the sorter. Keep its ordinal in the same
            // scratch buffer and grow only the component space, as before.
            // For ordinary runs both ordinals fit in the original eight-byte scratch.
            bool widePeer = samePeer is not null && input.Count > uint.MaxValue;
            var keyScratch = new byte[ordering is null ? (widePeer ? 2 : 1) * sizeof(long) : bound];
            long peer = 0;
            object?[]? previous = null;
            sorter = StorageTempSorter.Create(input.Statement, grant, bound, 64);
            SqlRowCollector.ObserveSpill?.Invoke(ordering is null ? "window-ordinal-sorting" : "window-key-sorting");
            foreach (var record in input.Read(token))
            {
                token.ThrowIfCancellationRequested();
                if (record.Length != 1 + oldKeyCount + width || record[0] is not long ordinal)
                { throw new SqlExecutionException(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged); }
                var row = record[(1 + oldKeyCount)..];
                var keys = new object?[columns.Length];
                long keyBytes = 5;
                if (ordering is not null)
                {
                    for (int k = 0; k < keys.Length; k++)
                    {
                        if (evaluateKeys)
                        {
                            await PrepareSubqueriesAsync(ordering[k].Key, row, statement, token).ConfigureAwait(false);
                            keys[k] = evaluator.Evaluate(ordering[k].Key, row);
                        }
                        else { keys[k] = record[1 + k]; }
                        if (!SqlTempRowCodec.TryGetLength(keys.AsSpan(k, 1), out int cellBytes))
                        { throw SqlTempRowCodec.EncodingRefusal(budget); }
                        if ((keyBytes += cellBytes - 5L) > capacity) { throw SqlExecutionException.StatementMemoryBudget(budget); }
                    }
                }
                int keyLength = 0;
                object?[] value;
                if (ordering is null)
                {
                    value = record;
                    // The input is already in prefix order. Keep each peer set together
                    // during ordinal restoration instead of sorting the window keys again.
                    if (samePeer is not null)
                    {
                        if (previous is not null && !samePeer(previous, record)) { peer++; }
                        previous = record;
                        if (widePeer)
                        {
                            BinaryPrimitives.WriteInt64BigEndian(keyScratch, peer);
                            keyLength = sizeof(long);
                        }
                        else { ordinal |= peer << 32; }
                    }
                }
                else
                {
                    while (!TryWriteSortKey(keys, columns, families, keyScratch.AsSpan(..^sizeof(long)), out keyLength, out bool compatible))
                    {
                        if (!compatible) { throw SqlTempRowCodec.EncodingRefusal(budget); }
                        if (keyScratch.Length == capacity) { throw SqlExecutionException.StatementMemoryBudget(budget); }
                        int next = Math.Min(capacity - sizeof(long), (keyScratch.Length - sizeof(long)) * 2);
                        keyScratch = new byte[next + sizeof(long)];
                    }
                    value = new object?[1 + keys.Length + width]; value[0] = record[0];
                    keys.CopyTo(value, 1); row.CopyTo(value, 1 + keys.Length);
                }
                BinaryPrimitives.WriteInt64BigEndian(keyScratch.AsSpan(keyLength), ordinal);
                keyLength += sizeof(long);
                if (!SqlTempRowCodec.TryGetSpillLength(value, statement.Metrics, budget, out int length)) { throw SqlTempRowCodec.EncodingRefusal(budget); }
                if (16L + keyLength + length > capacity) { throw SqlExecutionException.StatementMemoryBudget(budget); }
                if (!SqlTempRowCodec.TryEncode(value, statement.Metrics, out var encoded)) { throw SqlTempRowCodec.EncodingRefusal(budget); }
                maximumDecoded = Math.Max(maximumDecoded, SqlTempRowCodec.DecodedBytes(value));
                SqlTempSort.Append(input.Statement, ref sorter, ref bound, keyScratch.AsSpan(0, keyLength), encoded, budget, token);
            }
            reader = sorter.Complete(token);
            SqlSortSpillMetrics.Record(statement.Metrics, input.Statement, sorter);
            SqlHashSpillMetrics.Sort(statement.Metrics, input.Statement, sorter);
            SqlWindowSpillMetrics.Record(statement.Metrics, group.Stage ?? group, input.Statement, sorter);
            SqlRowCollector.ObserveSpill?.Invoke(ordering is null ? "window-ordinal" : "window-keys");
        }
        // A sorter can fail while unwinding flushed runs. Keep the initiating error,
        // and close an untransferred reader if an observation fails after Complete.
        catch (Exception failure) { sortFailure = failure; throw; }
        finally
        {
            try
            {
                if (sortFailure is not null) { CloseReader(sortFailure); }
                try { sorter?.Dispose(); }
                catch (AggregateException cleanup)
                {
                    var failure = SqlSpilledResultSet.TranslateCleanup(cleanup);
                    if (sortFailure is null) { CloseReader(failure); throw failure; }
                    sortFailure.Data[nameof(StorageTempSorter)] = failure;
                }
            }
            finally { statement.Metrics.ReleasePlainSelectMemory(grant + metadata); }
        }
        return new SqlWindowInputSpool(statement.Metrics, budget, input.Statement, reader!, maximumDecoded, input.Count);

        void CloseReader(Exception original)
        {
            try { reader?.Dispose(); }
            catch (AggregateException cleanup) { original.Data[nameof(StorageTempSortReader)] = SqlSpilledResultSet.TranslateCleanup(cleanup); }
            catch (StorageTempException cleanup) { original.Data[nameof(StorageTempSortReader)] = SqlSpilledResultSet.Translate(cleanup); }
        }
    }
}
