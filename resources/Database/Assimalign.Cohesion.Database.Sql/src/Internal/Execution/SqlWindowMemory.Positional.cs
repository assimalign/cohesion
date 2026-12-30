using System;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal partial class SqlWindowMemory
{
    // The common case has no identity table. Only wide values enter the stage's ledger.
    internal sealed class Positional : Stage
    {
        private long _listBytes;
        private readonly long _fixedBytes;

        internal Positional(SqlStatementMetrics metrics, long budget, long fixedBytes) : base(metrics, budget)
            => _fixedBytes = 1024 + fixedBytes;

        internal bool Active { get; private set; } = true;
        internal bool PassScanRows { get; init; }
        internal long Credit { get; set; }
        internal List<object?[]>? OwnedRows { get; private set; }

        internal void RetainInput(List<object?[]> rows, object?[] row, bool canSpill, CancellationToken token)
        {
            try
            {
                OwnedRows = rows;
                if (rows.Count == rows.Capacity)
                {
                    int capacity = rows.Count == 0 ? 4 : checked(rows.Count * 2);
                    long bytes = 24L + 8L * capacity;
                    Reserve(bytes);
                    rows.Capacity = capacity;
                    Release(_listBytes);
                    _listBytes = bytes;
                }
                RetainRow(row);
            }
            catch (SqlExecutionException refusal) when (!canSpill && SqlWindowInputSpool.IsMemoryRefusal(refusal))
            {
                Recount(rows, token);
                Retain(row);
            }
        }

        internal void ReleaseList()
        {
            OwnedRows = null;
            Release(_listBytes);
            _listBytes = 0;
        }

        // The projected list and collectors that manage their own capacity carry the
        // ordinary per-row reference buffer allowance. The owned input pays actual capacity.
        private long ArrayBytes(object?[] row)
            => (ProjectingResult || OwnedRows is null ? 48L : 24L) + 8L * row.Length;

        internal void RetainRow(object?[] row)
        {
            long bytes = ArrayBytes(row);
            int retained = 0;
            try
            {
                for (; retained < row.Length; retained++)
                {
                    var value = row[retained];
                    long size = Size(value);
                    if (size < SqlSelectMemory.WideValueThreshold) { bytes += size; }
                    else { RetainValue(value!); }
                }
                Reserve(bytes);
            }
            catch
            {
                for (int i = 0; i < retained; i++)
                { if (Size(row[i]) >= SqlSelectMemory.WideValueThreshold) { ReleaseValue(row[i]!); } }
                throw;
            }
        }

        internal void DropRow(object?[] row, bool ownedInput = false)
        {
            long bytes = ownedInput ? 24L + 8L * row.Length : ArrayBytes(row);
            foreach (var value in row)
            {
                long size = Size(value);
                if (size < SqlSelectMemory.WideValueThreshold) { bytes += size; }
                else { ReleaseValue(value!); }
            }
            Release(bytes);
        }

        internal void Keep(object? value)
        {
            long size = Size(value);
            if (size >= SqlSelectMemory.WideValueThreshold) { RetainValue(value!); }
            else if (size != 0) { Reserve(size); }
        }

        // Use the actual width of the ordinary boxed numbers. For compound values
        // include the retained payloads, including both strings in a CHAR.
        private static long Size(object? value) => value switch
        {
            null => 0,
            int or long or short or sbyte or bool or double or float or DateTime or DateOnly or TimeOnly or TimeSpan => 24,
            _ => SqlHashJoinTable.ValueBytes(value),
        };

        // Transfer the existing grant in place. Keep it charged even while enumerating the
        // first rows of the new account. A refusal leaves all rows available for a file.
        internal void Recount(IReadOnlyList<object?[]>? rows, CancellationToken token, int? prefix = null)
        {
            Active = false;
            ProjectingResult = RunsOnce = false;
            OwnedRows = null;
            _entries = [];
            _buckets = [];
            _free = -1;
            _count = 0;
            _listBytes = 0;
            Credit = _reserved - _fixedBytes;
            try
            {
                int count = prefix ?? rows?.Count ?? 0;
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Retain(rows![i]);
                }
                Release(Credit);
            }
            finally
            {
                // A partial recount can still be followed by a spill. Keep the
                // unvisited suffix charged until the stage resets its account.
                Credit = 0;
            }
        }
    }
}
