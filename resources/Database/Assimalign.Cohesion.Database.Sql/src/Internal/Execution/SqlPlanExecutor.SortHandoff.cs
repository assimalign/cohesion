using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Only this SELECT already owns its complete input. Ordered aggregates
    // have a separate admission policy and continue to use SortRows.
    private List<object?[]> SortEncodedRows(List<object?[]> rows, IReadOnlyList<SqlBoundOrdering> orderBy,
        SqlExpressionEvaluator evaluator, CancellationToken token, bool captureBudgetRefusal, long sourceBytes, SqlDatabaseSession? owner)
    {
        _catalog.ObserveSortForTest?.Invoke("list");
        long scratch = 0;
        void Reserve(long bytes) => ReserveSelectMemory(ref scratch, bytes);
        void Release(long bytes)
        {
            if (scratch == 0) { return; }
            _metrics!.ReleasePlainSelectMemory(bytes);
            scratch -= bytes;
        }

        try
        {
            SqlByteOrder order;
            try { order = new SqlByteOrder(orderBy, Reserve, Release, token); }
            catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
            { return SortRows(rows, orderBy, evaluator, token, captureBudgetRefusal); }
            var keys = order.Keys;
            for (int i = 0; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                for (int k = 0; k < keys.Length; k++)
                { keys[k] = evaluator.Evaluate(orderBy[k].Key, rows[i]); }
                try
                {
                    if (order.Encode(keys, budget: _definitions.StatementMemoryBudget))
                    {
                        order.Add();
                        continue;
                    }
                }
                catch (SqlExecutionException failure) when (SqlWindowInputSpool.IsMemoryRefusal(failure))
                {
                    if (captureBudgetRefusal && CanHandOff(order, rows, sourceBytes + scratch, owner!, token))
                    {
                        order.Sort();
                        throw new SqlSortBudgetHandoff(order, scratch, failure);
                    }
                }
                // A shared, wide source value can fit by identity even when
                // its encoded copies do not. Transfer the evaluated prefix,
                // including this candidate, to the value sort's ledger. It
                // can still hand off its own rows.
                long retained = scratch;
                ReleaseSelectMemory(ref scratch);
                try { return SortRows(rows, orderBy, evaluator, token, captureBudgetRefusal, order); }
                catch (SqlSortBudgetHandoff partial) when (partial.Count <= order.Count)
                {
                    // The value grant failed partway through the evaluated prefix.
                    // Its remaining volatile keys and the pending vector still
                    // belong to the byte order. Stream those values into the file.
                    partial.Buffer = null;
                    order.DropReferences();
                    Reserve(retained);
                    order.Consumed();
                    order.Sort();
                    throw new SqlSortBudgetHandoff(order, scratch, partial.Failure, useValueCodec: true);
                }
            }
            order.SortAndPermute(rows);
            return rows;
        }
        finally { ReleaseSelectMemory(ref scratch); }
    }

    // A row leaves its list and the ledger together.
    private void DrainRow(List<object?[]> rows, int index, ref SqlSelectMemory memory)
    {
        if (memory.Bytes != 0)
        {
            long bytes = memory.RemoveRow(rows[index]);
            _metrics!.ReleasePlainSelectMemory(bytes);
            memory.Bytes -= bytes;
        }
        rows[index] = [];
    }

    // The arena of a file takes the place of the rows. It has to hold the widest
    // record, with a copy of each value that several rows share in memory. The
    // pending key may not be encoded yet, so its values bound its width.
    private bool CanHandOff(SqlByteOrder order, List<object?[]> rows, long released, SqlDatabaseSession owner, CancellationToken token)
    {
        long budget = _definitions.StatementMemoryBudget;
        long allowance = SqlRowCollector.PrefixAllowance(owner, _metrics!);
        long total = order.KeyBytes + 16L * rows.Count + order.PendingWidth();
        if (total > allowance) { return false; }
        long key = 0, width = 0;
        foreach (object? value in order.Keys) { key += 2 * SqlHashJoinTable.ValueBytes(value); }
        for (int i = 0; i < order.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            key = Math.Max(key, order.KeyLength(i));
        }
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (!SqlTempRowCodec.TryGetSpillLength(row, _metrics!, budget, out int length)) { return false; }
            total += length;
            if (total > allowance) { return false; }
            width = Math.Max(width, length);
        }
        long grant = budget - (_metrics!.HashMemoryBytes - released) - StorageTempSpace.PageSize - width;
        return SqlTempSort.Bound(grant) >= 16 && 16 + key + width <= SqlTempSort.Bound(grant, 2);
    }

    private DatabaseResult MaterializeSortHandoff(SqlSortBudgetHandoff handoff, List<object?[]> rows,
        ref SqlSelectMemory sourceMemory, IReadOnlyList<SqlProjection> projections,
        IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset, bool distinct,
        SqlExpressionEvaluator evaluator, CancellationToken token, SqlDatabaseSession owner)
    {
        // Own the source ledger locally: the draining iterator must release each row before
        // CreateWithSortedPrefix allocates its arena. No page latch spans a temp-space call;
        // source scans have completed, then statement/run locks precede private file I/O.
        var memory = sourceMemory; sourceMemory = default;
        long budget = _definitions.StatementMemoryBudget;
        long other = _metrics!.HashMemoryBytes - memory.Bytes;
        long arena = 0, scratch = 0;
        SqlStagedSortSource? source = null;
        StorageTempSorter? sorter = null;
        Exception? failure = null;
        try
        {
            int maximum = 0;
            long maximumDecodedRowBytes = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                maximumDecodedRowBytes = Math.Max(maximumDecodedRowBytes, SqlTempRowCodec.DecodedBytes(rows[i]));
                if (i < handoff.Count) { continue; }
                if (!SqlTempRowCodec.TryGetSpillLength(rows[i], _metrics, budget, out int length)) { throw handoff.Failure; }
                maximum = Math.Max(maximum, length);
            }
            long readBytes = handoff.Count < rows.Count ? StorageTempSpace.PageSize + (long)maximum : 0;
            long grant = Math.Min(int.MaxValue, budget - other - readBytes);
            int bound = SqlTempSort.Admit(grant, SqlTempSort.Bound(grant), maximum + 16L, budget);
            if (grant < 65536 || bound < 16) { throw handoff.Failure; }
            var records = handoff.Order;
            var bytes = handoff.UseValueCodec ? null : records;
            int prefixWidth = 0;
            var collations = bytes is null ? orderBy.MapToArray(order => order.Collation.Resolve(evaluator.SubqueryValues)) : [];
            var columns = bytes is not null ? [] : orderBy.MapToArray((order, i) => new SqlTempSortKeyCodec.Column(order.IsDescending, order.NullsFirst, collations[i]));
            var families = new byte[columns.Length];
            for (int i = 0; i < handoff.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (bytes is not null)
                {
                    if (!SqlTempRowCodec.TryGetSpillLength(rows[bytes.Row(i)], _metrics, budget, out int length))
                    { throw handoff.Failure; }
                    int width = bytes.KeyLength(i);
                    prefixWidth = Math.Max(prefixWidth, width);
                    bound = SqlTempSort.Admit(grant, bound, 16L + width + length, budget);
                    continue;
                }
                var entry = ValueEntry(i);
                if (!SqlTempSortKeyCodec.TryEncode(entry.Keys, columns, families, out var key)
                    || !SqlTempRowCodec.TryGetSpillLength(entry.Row, _metrics, budget, out int size))
                { throw handoff.Failure; }
                bound = SqlTempSort.Admit(grant, bound, 16L + key.Length + size, budget);
            }

            _metrics.ReservePlainSelectMemory(handoff.ScratchBytes, budget); scratch = handoff.ScratchBytes;
            SqlOperatorSpillRefusal.RecordOutputHandoff(_metrics, handoff.Failure);
            source = new SqlStagedSortSource(owner, _metrics, budget, budget - other);
            int remaining = rows.Count - handoff.Count;
            for (int i = handoff.Count; i < rows.Count; i++)
            {
                source.Append(rows[i], token); DrainRow(rows, i, ref memory);
            }
            source.Seal(token);
            int[]? order = null;
            if (records is null)
            {
                order = SqlListExtensions.Ordinals(0, handoff.Count);
                try
                {
                    Array.Sort(order, (left, right) =>
                    {
                        token.ThrowIfCancellationRequested();
                        var a = handoff.Buffer![left].Keys;
                        var b = handoff.Buffer[right].Keys;
                        for (int i = 0; i < columns.Length; i++)
                        {
                            int compared = CompareOrderingValues(a[i], b[i], orderBy[i].IsDescending ? -1 : 1,
                                orderBy[i].NullsFirst ? -1 : 1, collations[i]);
                            if (compared != 0) { return compared; }
                        }
                        return left.CompareTo(right);
                    });
                }
                catch (InvalidOperationException exception) when (exception.InnerException is DatabaseException or OperationCanceledException)
                { ExceptionDispatchInfo.Throw(exception.InnerException); throw; }

            }

            byte[]? prefix = bytes is { PendingComplete: true } && prefixWidth > 0 ? new byte[Math.Max(16, prefixWidth)] : null;
            SqlRowCollector.ObserveSpill?.Invoke("handoff");
            sorter = StorageTempSorter.CreateWithSortedPrefix(source.Statement, grant, bound, DrainPrefix(), 64, token);
            _metrics.ReservePlainSelectMemory(grant, budget); arena = grant;
            SqlRowCollector.ObserveSpill?.Invoke("arena");
            if (remaining != 0)
            {
                bool pending = records is not null;
                var keys = records?.Keys ?? new object?[orderBy.Count];
                bytes?.PrepareSpill();
                foreach (var row in source.Read(token))
                {
                    // The first staged row caused the refusal. Its key expressions
                    // already ran, even if growing their byte buffer failed.
                    if (!pending)
                    {
                        for (int i = 0; i < keys.Length; i++)
                        { token.ThrowIfCancellationRequested(); keys[i] = evaluator.Evaluate(orderBy[i].Key, row); }
                    }
                    ReadOnlyMemory<byte> key;
                    if (pending && bytes is { PendingComplete: true }) { key = bytes.Pending; }
                    else if (!TryFileKey(bytes, keys, columns, families, out key)) { throw handoff.Failure; }
                    if (!SqlTempRowCodec.TryEncode(row, _metrics, out var value)) { throw handoff.Failure; }
                    pending = false;
                    SqlRowCollector.ObserveSpill?.Invoke("append");
                    SqlTempSort.Append(source.Statement, ref sorter, ref bound, key.Span, value, budget, token);
                }
            }
            SqlRowCollector.ObserveSpill?.Invoke("complete");
            var reader = sorter.Complete(token);
            SqlSortSpillMetrics.Record(_metrics, source.Statement, sorter);
            sorter.Dispose(); sorter = null;
            _metrics.ReleasePlainSelectMemory(arena); arena = 0;
            source.Transfer();
            SqlSpilledResultSet result;
            try
            { result = new SqlSpilledResultSet(((DatabaseResultSet)MaterializeProjected(projections, [])).Columns,
                source.Statement, reader, offset?.Count ?? 0, limit?.Count ?? -1, owner, grant, maximumDecodedRowBytes,
                _metrics.LargeValueSources, ownsStatement: !source.SharedStatement, stageResult: _metrics!.IsStageResult, internalResult: _metrics.IsInternalResult); }
            catch (Exception exception) { if (!source.SharedStatement) { SqlSpilledResultSet.ReleaseAfterFailure(source.Statement, exception); } throw; }
            try
            {
                result.Transform(row => ProjectRow(row, projections, evaluator, token), _metrics, budget, token);
                if (distinct) { result.Deduplicate(new GroupKeyComparer(projections.MapToArray(p => p.Collation.Resolve(evaluator.SubqueryValues))), _metrics, budget, token); }
                result.CaptureMetrics(_metrics); return result;
            }
            catch (Exception exception) { result.DisposeAfterFailure(exception); throw; }

            (object?[] Row, object?[] Keys) ValueEntry(int index)
                => handoff.Buffer is { } buffer ? buffer[index]
                    : (rows[records!.Row(index)], records.Values(index, null, cache: false));

            IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value)> DrainPrefix()
            {
                for (int i = 0; i < handoff.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (bytes is not null)
                    {
                        int slot = bytes.Row(i);
                        if (!SqlTempRowCodec.TryEncode(rows[slot], _metrics, out var data)) { throw handoff.Failure; }
                        DrainRow(rows, slot, ref memory);
                        yield return (bytes.Key(i, prefix), data);
                        continue;
                    }
                    int index = order?[i] ?? i;
                    var entry = ValueEntry(index);
                    if (!SqlTempSortKeyCodec.TryEncode(entry.Keys, columns, families, out var key)
                        || !SqlTempRowCodec.TryEncode(entry.Row, _metrics, out var value)) { throw handoff.Failure; }
                    if (handoff.Buffer is { } buffer) { buffer[index] = default; }
                    DrainRow(rows, records?.Row(i) ?? index, ref memory); entry = default;
                    yield return (key, value);
                }
                rows.Clear(); rows.Capacity = 0; memory.Clear();
                handoff.Buffer = null; order = null; prefix = null;
                records?.ReleaseRecords();
                _metrics.ReleasePlainSelectMemory(scratch); scratch = 0;
                SqlRowCollector.ObserveSpill?.Invoke("drained");
            }
        }
        catch (StorageTempException exception) { failure = SqlSpilledResultSet.Translate(exception); throw failure; }
        catch (AggregateException exception) { failure = SqlSpilledResultSet.TranslateCleanup(exception); throw failure; }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            handoff.Buffer = null;
            try
            {
                SqlExecutionException? cleanupFailure = null;
                try { sorter?.Dispose(); }
                catch (AggregateException exception)
                {
                    cleanupFailure = SqlSpilledResultSet.TranslateCleanup(exception);
                }
                try { source?.Dispose(); }
                catch (SqlExecutionException cleanup)
                {
                    if (cleanupFailure is null) { cleanupFailure = cleanup; }
                    else { cleanupFailure.Data[nameof(SqlStagedSortSource)] = cleanup; }
                }
                if (cleanupFailure is not null)
                {
                    if (failure is null) { throw cleanupFailure; }
                    failure.Data[nameof(StorageTempSorter)] = cleanupFailure;
                }
            }
            finally
            {
                _metrics.ReleasePlainSelectMemory(arena + scratch);
                ReleaseSelectMemory(ref memory);
            }
        }
    }
}
