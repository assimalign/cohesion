using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// What an UPDATE or DELETE of more rows than one bracket writes keeps from batch to batch.
[DebuggerDisplay("DML batches: {Written} of {Places.Count}")]
[DebuggerTypeProxy(typeof(SqlDmlBatches.DebugView))]
internal sealed class SqlDmlBatches : IDisposable
{
    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private SqlRowPlaces.Reader? _reader;
    private long _reserved;

    internal SqlDmlBatches(SqlStatementMetrics metrics, long budget, SqlDatabaseSession? owner)
    {
        _metrics = metrics;
        _budget = budget;
        Owner = owner;
        Places = new SqlRowPlaces(metrics, budget, owner);
    }

    internal SqlDatabaseSession? Owner { get; }

    internal SqlRowPlaces Places { get; }

    // The indexes a batch writes, and the unique ones that wait until every old key is gone.
    internal List<SqlLiveIndex>? Indexes { get; set; }
    internal List<SqlLiveIndex>? LateIndexes { get; set; }

    // The new row versions, for the late indexes.
    internal SqlRowPlaces? NewPlaces { get; set; }

    internal List<object?[]>? Returned { get; set; }
    internal long Written { get; set; }

    // The first batch, when its new rows were computed before the statement went on in batches.
    internal List<((PageId PageId, int SlotIndex) Location, object?[] OldValues, object?[] NewValues, byte[] NewVersion)>? Computed { get; set; }

    // Whether every row of the statement was read into the list of targets.
    internal bool HasReadRows { get; set; }

    // A row that was read and did not fit its batch.
    internal ((PageId PageId, int SlotIndex) Location, object?[] Values)? Pending { get; set; }

    internal SqlRowPlaces.Reader Reader => _reader ??= Places.Read();

    internal List<((PageId PageId, int SlotIndex) Location, object?[] OldValues, object?[] NewValues, byte[] NewVersion)>? TakeComputed()
    {
        var computed = Computed;
        Computed = null;
        return computed;
    }

    // From here on the batches are the new row versions.
    internal void ReadNewPlaces()
    {
        HasReadRows = false;
        _reader?.Dispose();
        _reader = NewPlaces!.Read();
    }

    // Working memory of one batch. A row that is larger than a batch counts as a full one: its
    // large values are charged on their own when the new row is encoded.
    internal void Reserve(long bytes)
    {
        Release();
        bytes = Math.Max(0, Math.Min(Math.Min(bytes, 2 * SqlDmlTargets.BatchBytes(_budget)), _budget - _metrics.HashMemoryBytes));
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        _reserved = bytes;
    }

    internal void Release()
    {
        _metrics.ReleasePlainSelectMemory(_reserved);
        _reserved = 0;
    }

    public void Dispose()
    {
        Release();
        _reader?.Dispose();
        try { NewPlaces?.Dispose(); }
        finally { Places.Dispose(); }
    }

    private sealed class DebugView
    {
        private readonly SqlDmlBatches _target;

        public DebugView(SqlDmlBatches value)
        {
            _target = value;
        }

        public long Rows => _target.Places.Count;
        public long Written => _target.Written;
        public bool IsSpilled => _target.Places.IsSpilled;
    }
}
