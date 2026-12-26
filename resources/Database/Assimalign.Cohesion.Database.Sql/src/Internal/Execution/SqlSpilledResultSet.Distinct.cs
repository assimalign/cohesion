using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlSpilledResultSet
{
    private void SortDistinct(IReadOnlyList<Collation> collations, SqlStatementMetrics metrics, long budget, CancellationToken token)
    {
        // Only keys and ordinals enter the sorters. The original encodings stay in
        // arrival order, including every bit of the first representative's payload.
        using var input = _distinct!;
        using var winners = _statement.CreateRun(token);
        using (var keys = _statement.CreateRun(token))
        {
            EncodeDistinctKeys(input, keys, collations, metrics, budget, token);
            SortDistinctRun(keys, winners, null, metrics, budget, token);
        }
        _distinct = _statement.CreateRun(token);
        SortDistinctRun(winners, _distinct, input, metrics, budget, token);
    }

    private void EncodeDistinctKeys(StorageTempRun input, StorageTempRun keys, IReadOnlyList<Collation> collations,
        SqlStatementMetrics metrics, long budget, CancellationToken token)
    {
        // Finish decoding before allocating a merge arena. A wide row can fit one
        // reader and a key but leave too little space for two additional merge heads.
        long scratch = 2L * StorageTempSpace.PageSize + input.MaximumRecordLength + _maximumDecodedRowBytes
            + 512 + 32L * collations.Count;
        long available = metrics.RemainingHashMemory(budget, scratch + sizeof(long));
        long capacity = Math.Min(available - scratch, int.MaxValue / 3);
        // A key has to fit the following sort alongside its two read heads.
        capacity = Math.Min(capacity, (available - StorageTempSpace.PageSize - 512 - 32768
            - 2 * (StorageTempSpace.PageSize + 16)) / 3);
        if (capacity < sizeof(long)) { throw SqlExecutionException.StatementMemoryBudget(budget); }
        metrics.ReservePlainSelectMemory(scratch + capacity, budget);
        try
        {
            var columns = new SqlTempSortKeyCodec.Column[collations.Count];
            for (int i = 0; i < columns.Length; i++) { columns[i] = new(false, true, collations[i]); }
            var families = new byte[columns.Length];
            var key = new byte[(int)capacity];
            using var reader = new Cursor(input);
            long ordinal = 0;
            while (reader.MoveNext(token, out var encoded))
            {
                // Prefix-free SQL components make the final eight bytes a strict
                // tie breaker even for NULL, normalized numbers and collated text.
                if (!TryWriteDistinctKey(Decode(encoded.Span), columns, families,
                    key.AsSpan(..^sizeof(long)), out int length))
                { throw SqlExecutionException.StatementMemoryBudget(budget); }
                BinaryPrimitives.WriteInt64BigEndian(key.AsSpan(length), ordinal++);
                keys.Append(key.AsSpan(0, length + sizeof(long)), token);
            }
            keys.Seal(token);
        }
        finally { metrics.ReleasePlainSelectMemory(scratch + capacity); }
    }

    internal static bool TryWriteDistinctKey(ReadOnlySpan<object?> row, ReadOnlySpan<SqlTempSortKeyCodec.Column> columns,
        Span<byte> families, Span<byte> destination, out int length)
    {
        length = 0;
        if (row.Length != columns.Length || families.Length != columns.Length) { return false; }
        Span<byte> elementFamily = stackalloc byte[1];
        for (int i = 0; i < row.Length; i++)
        {
            var column = columns.Slice(i, 1);
            if (SqlLargeValue.Read(row[i]) is not SqlArray array)
            {
                if (!SqlPlanExecutor.TryWriteSortKey(row.Slice(i, 1), column, families.Slice(i, 1),
                    destination[length..], out int written, out _)) { return false; }
                length += written;
                continue;
            }

            // The index codec builds a second, growing buffer for an entire array.
            // Equality only needs the element type, count and each scalar identity.
            // SqlArray.CompareElements changes NaN placement but not its equality.
            byte family = SqlValueComparer.ComparisonFamily(array);
            if (families[i] != 0 && families[i] != family || destination.Length - length < 6) { return false; }
            families[i] = family;
            destination[length++] = 128;
            destination[length++] = (byte)array.Element.Type;
            BinaryPrimitives.WriteInt32BigEndian(destination[length..], array.Values.Length);
            length += sizeof(int);
            elementFamily.Clear();
            for (int j = 0; j < array.Values.Length; j++)
            {
                if (!SqlPlanExecutor.TryWriteSortKey(array.Values.AsSpan(j, 1), column, elementFamily,
                    destination[length..], out int written, out _)) { return false; }
                length += written;
            }
        }
        return true;
    }

    private void SortDistinctRun(StorageTempRun keys, StorageTempRun output, StorageTempRun? rows,
        SqlStatementMetrics metrics, long budget, CancellationToken token)
    {
        // Reuse the generation buffer for the previous identity in the first merge.
        // The second merge needs a payload reader and a writer beside its read heads.
        long scratch = 512L + StorageTempSpace.PageSize + keys.MaximumRecordLength;
        if (rows is not null) { scratch += StorageTempSpace.PageSize + (long)rows.MaximumRecordLength; }
        long grant = Math.Min(int.MaxValue, metrics.RemainingHashMemory(budget, scratch + 65536) - scratch);
        int bound = keys.MaximumRecordLength + 16;
        if (grant < 65536 || bound > SqlTempSort.Bound(grant, 2))
        { throw SqlExecutionException.StatementMemoryBudget(budget); }
        metrics.ReservePlainSelectMemory(scratch + grant, budget);
        try
        {
            using var sorter = StorageTempSorter.Create(_statement, grant, bound, 64);
            SqlRowCollector.ObserveSpill?.Invoke(rows is null ? "distinct-keys" : "distinct-ordinals");
            var buffer = new byte[keys.MaximumRecordLength];
            using (var reader = keys.OpenReader(StorageTempSpace.PageSize))
            {
                while (reader.TryRead(buffer, out int length, token))
                { sorter.Append(buffer.AsSpan(0, length), [], token); }
            }
            keys.Dispose();
            using var sorted = sorter.Complete(token);
            SqlSortSpillMetrics.AddSort(metrics, sorter);
            if (rows is null) { SelectFirstOrdinals(sorted, buffer, output, token); }
            else { RestoreDistinctOrder(sorted, rows, output, token); }
            output.Seal(token);
        }
        finally { metrics.ReleasePlainSelectMemory(scratch + grant); }
    }

    private void SelectFirstOrdinals(StorageTempSortReader sorted, Span<byte> buffer, StorageTempRun winners, CancellationToken token)
    {
        int previous = -1;
        while (sorted.MoveNext(token))
        {
            var record = sorted.Key.Span;
            if (record.Length < sizeof(long) || record.Length > buffer.Length) { throw DamagedDistinctRun(); }
            var identity = record[..^sizeof(long)];
            if (previous >= 0 && identity.SequenceEqual(buffer[..previous])) { continue; }
            identity.CopyTo(buffer);
            previous = identity.Length;
            winners.Append(record[^sizeof(long)..], token);
        }
    }

    private void RestoreDistinctOrder(StorageTempSortReader sorted, StorageTempRun input, StorageTempRun output, CancellationToken token)
    {
        // A single forward pass also handles chained records. No random reads or
        // retained row references are needed to recover the winning encodings.
        using var rows = new Cursor(input);
        long current = -1;
        while (sorted.MoveNext(token))
        {
            if (sorted.Key.Length != sizeof(long)) { throw DamagedDistinctRun(); }
            long winner = BinaryPrimitives.ReadInt64BigEndian(sorted.Key.Span);
            if (winner <= current || winner >= input.RecordCount) { throw DamagedDistinctRun(); }
            ReadOnlyMemory<byte> row;
            do
            {
                if (!rows.MoveNext(token, out row)) { throw DamagedDistinctRun(); }
                current++;
            }
            while (current < winner);
            output.Append(row.Span, token);
        }
    }

    private SqlExecutionException DamagedDistinctRun()
        => new(StorageTempException.DamageCode, ErrorMessages.SpillRowDamaged, location: Location);
}
