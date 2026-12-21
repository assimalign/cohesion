using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Start with the ordinary sixteen-way merge. Wider records can trade merge
// fan-in for larger read heads, down to two pages and two complete records.
internal static class SqlTempSort
{
    internal static int Bound(long grant, int ways = 16)
        => (int)((Math.Min(grant, int.MaxValue) - 32768) / ways - StorageTempSpace.PageSize);

    internal static int Admit(long grant, int bound, long required, long budget)
    {
        // A wider row may trade fan-in for space after the phase has
        // admitted its minimum arena, including the fixed run directory.
        if (bound < 16) { throw SqlExecutionException.StatementMemoryBudget(budget); }
        if (required <= bound) { return bound; }
        if (required > Bound(grant, 2)) { throw SqlExecutionException.SpillRowBudget(required, budget); }
        return (int)required;
    }

    // A streaming source can first encounter a wider row after handing off its
    // prefix. Drain the previous stable merge before allocating the new arena.
    // Its equal keys precede every subsequent append. No expression is replayed.
    private static StorageTempSorter Widen(StorageTempStatement statement, StorageTempSorter sorter,
        long grant, int bound, CancellationToken token)
    {
        using var prefix = sorter.Complete(token);
        sorter.Dispose();
        if (prefix.BufferBytes == 0) { return StorageTempSorter.Create(statement, grant, bound, 64); }
        return StorageTempSorter.CreateWithSortedPrefix(statement, grant, bound, Rows(prefix, token), 64, token);
    }

    private static IEnumerable<(ReadOnlyMemory<byte> Key, ReadOnlyMemory<byte> Value)> Rows(
        StorageTempSortReader prefix, CancellationToken token)
    {
        while (prefix.MoveNext(token)) { yield return (prefix.Key, prefix.Value); }
        prefix.Dispose();
    }

    internal static void Append(StorageTempStatement statement, ref StorageTempSorter sorter, ref int bound,
        ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, long budget, CancellationToken token)
    {
        long size = 16L + key.Length + value.Length;
        if (size > bound)
        {
            long grant = sorter.MemoryGrant;
            Admit(grant, bound, size, budget);
            bound = Bound(grant, 2);
            sorter = Widen(statement, sorter, grant, bound, token);
        }
        sorter.Append(key, value, token);
    }
}
