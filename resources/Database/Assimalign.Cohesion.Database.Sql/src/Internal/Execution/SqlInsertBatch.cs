using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// The rows one statement bracket of an INSERT ... SELECT writes, and what the statement
// keeps of the brackets before it: the savepoint, the count of written rows and the RETURNING rows.
internal sealed partial class SqlInsertBatch : List<object?[]>, IDisposable
{
    private const int maximumRows = 1024;
    private const int budgetShare = 64;
    // A dictionary entry and its bucket.
    private const long missingOverhead = 64;

    private readonly SqlStatementMetrics _metrics;
    private readonly long _budget;
    private readonly bool _isWhole;
    private SqlSelectMemory _memory;
    private SqlSelectMemory _source;
    private SqlSelectMemory _returnedMemory;
    private long _stagedBytes;

    internal SqlInsertBatch(SqlInsertSelectPlan plan, bool isWhole, SqlStatementMetrics metrics, long budget)
    {
        Overriding = plan.Overriding;
        _isWhole = isWhole;
        _metrics = metrics;
        _budget = budget;
    }

    // A whole batch never releases a row before the source drains. Use one wide-cell
    // map across that handoff so a repeated payload still costs just one entry.
    internal ref SqlSelectMemory Source => ref (_isWhole ? ref _memory : ref _source);

    internal SqlIdentityOverride Overriding { get; }
    internal TransactionSavepoint? Savepoint { get; set; }
    // The locks of the transaction before the first batch.
    internal LockStatementMark? Mark { get; set; }
    internal bool HasMore { get; set; }
    internal long Written { get; private set; }
    internal List<object?[]>? Returned { get; set; }

    // False when the row starts the next batch. A batch takes its first row whatever its size.
    internal bool TryAdd(object?[] row)
    {
        // Two row buffers (each with its own 32-byte list allowance) share wide cells.
        long bytes = _memory.EntryBytes(row, row, out bool wide, overhead: 64);
        if (!_isWhole)
        {
            long room = _budget - _metrics.HashMemoryBytes;
            if (Count != 0 && (Count >= maximumRows || bytes > room || _memory.Bytes + bytes > _budget / budgetShare))
            {
                return false;
            }
            bytes = Math.Min(bytes, room);
        }
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        _memory.Bytes += bytes;
        if (wide) { _memory.AddRow(row); }
        Add(row);
        return true;
    }

    // The encoded rows of the batch go with its rows.
    internal void ReserveStaged(long bytes)
    {
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        _memory.Bytes += bytes;
        _stagedBytes += bytes;
    }

    // ON CONFLICT encodes a batch again after it waited for a row.
    internal void ReleaseStaged()
    {
        _metrics.ReleasePlainSelectMemory(_stagedBytes);
        _memory.Bytes -= _stagedBytes;
        _stagedBytes = 0;
    }

    // The RETURNING rows of every batch stay until the result is handed over.
    internal void ReserveReturned(object?[] row)
    {
        long bytes = _returnedMemory.RowBytes(row, out bool wide);
        _metrics.ReservePlainSelectMemory(bytes, _budget);
        _returnedMemory.Bytes += bytes;
        if (wide) { _returnedMemory.AddRow(row); }
    }

    internal void Complete(long written)
    {
        Written += written;
        KeepMissingParents();
        Clear();
        Release(ref _memory);
        _stagedBytes = 0;
    }

    public void Dispose()
    {
        Release(ref _memory);
        Release(ref _source);
        Release(ref _returnedMemory);
        Release(ref _missingMemory);
        _metrics.ReleasePlainSelectMemory(_writtenBytes);
        _writtenBytes = 0;
    }

    private void Release(ref SqlSelectMemory memory)
    {
        _metrics.ReleasePlainSelectMemory(memory.Bytes);
        memory.Clear();
    }
}
