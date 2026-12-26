using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The rows one statement bracket of an UPDATE or DELETE writes. A statement whose rows fit one
// bracket keeps them here and nothing else.
[DebuggerDisplay("DML targets: {Count}")]
[DebuggerTypeProxy(typeof(SqlDmlTargets.DebugView))]
internal sealed class SqlDmlTargets : List<((PageId PageId, int SlotIndex) Location, object?[] Values)>, IDisposable
{
    internal const int MaximumRows = 1024;
    private const int minimumBatchBytes = 1024;
    private const int budgetShare = 64;

    private long _bytes;

    // Every row of the statement goes to one bracket, however many there are.
    internal bool IsWhole { get; private set; }

    // The statement's rows, when they are more than one bracket writes.
    internal SqlDmlBatches? Batches { get; set; }

    // Whether the statement began to write.
    internal bool HasWritten { get; set; }

    // False when the row starts the next bracket. A bracket takes its first row whatever its size.
    internal bool TryAdd(((PageId PageId, int SlotIndex) Location, object?[] Values) row, long budget)
    {
        if (Count != 0 && !IsWhole)
        {
            if (Count == 1) { _bytes = RowBytes(this[0].Values); }
            long bytes = RowBytes(row.Values);
            if (Count == MaximumRows || _bytes + bytes > BatchBytes(budget)) { return false; }
            _bytes += bytes;
        }
        Add(row);
        return true;
    }

    // How many bytes of rows one batch reads.
    internal static long BatchBytes(long budget) => Math.Max(budget / budgetShare, minimumBatchBytes);

    // Empties the list for another search.
    internal void Restart(bool isWhole)
    {
        Clear();
        Batches?.Dispose();
        Batches = null;
        IsWhole = isWhole;
    }

    // Takes this row and all later ones, however many there are.
    internal void AddWhole(((PageId PageId, int SlotIndex) Location, object?[] Values) row)
    {
        IsWhole = true;
        Add(row);
    }

    // Drops the rows that a batch wrote.
    internal void Complete(int count)
    {
        RemoveRange(0, count);
    }

    // What a batch holds while it is written: its rows, and about as much for the new values and their images.
    internal long Bytes => Count == 0 ? 0 : 2 * (Count == 1 ? RowBytes(this[0].Values) : _bytes);

    public void Dispose()
    {
        Batches?.Dispose();
    }

    private static long RowBytes(object?[] values)
    {
        long bytes = 80 + 8L * values.Length;
        foreach (object? value in values) { bytes += SqlHashJoinTable.ValueBytes(value); }
        return bytes;
    }

    private sealed class DebugView
    {
        private readonly SqlDmlTargets _target;

        public DebugView(SqlDmlTargets value)
        {
            _target = value;
        }

        public int Count => _target.Count;
        public bool IsWhole => _target.IsWhole;
        public SqlDmlBatches? Batches => _target.Batches;
    }
}
