using System;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    private const int allocationReservationSize = 32;
    private bool _allocationClosed;

    // Disposal and allocation share the writer monitor, including cached values.
    // Closing waits for an in-flight reservation before either storage can close.
    internal void CloseAllocation()
    {
        lock (Writer()) { _allocationClosed = true; }
    }

    // Test-only observation/fault seams; no callback is installed by the engine.
    internal Action? AllocationEntering { get; set; }
    internal Action? ReservationCommitting { get; set; }
    internal Action? ReservationCommitted { get; set; }

    // The writer monitor serializes allocation with replacement and retirement.
    // Keep the refill closure off the cached path.
    private bool TryAllocate(SqlSequenceCounter counter, ulong id, int kind, long increment,
        long minimum, long maximum, bool cycle, out long value, CancellationToken cancellationToken)
    {
        Int128 next = counter.Next;
        if (next < minimum || next > maximum)
        {
            if (!cycle) { value = default; return false; }
            // PostgreSQL sequence.c:735-784: wrap to the directional bound, not START.
            next = increment > 0 ? minimum : maximum;
        }
        if (counter.Remaining == 0)
        {
            Int128 distance = increment > 0 ? maximum - next : next - minimum;
            Int128 step = increment > 0 ? (Int128)increment : -(Int128)increment;
            int count = (int)Int128.Min(allocationReservationSize, distance / step + 1);
            long last = (long)(next + (Int128)(count - 1) * increment);
            ReserveAllocation(counter, id, kind, next, count, last, cancellationToken);
            ReservationCommitted?.Invoke();
        }
        value = (long)next;
        counter.Next = next + increment;
        counter.Remaining--;
        return true;
    }

    private void ReserveAllocation(SqlSequenceCounter counter, ulong id, int kind, Int128 next, int count, long last,
        CancellationToken cancellationToken)
    {
        var record = EncodeAllocation(kind, id, last, isCalled: true);
        Write(unchecked((long)id), cancellationToken, transaction =>
        {
            var location = _storage.Upsert(transaction, metadataOwner, counter.Location, record);
            ReservationCommitting?.Invoke();
            return () =>
            {
                counter.Location = location;
                counter.Remaining = count;
                counter.Next = next;
                counter.Reserved = last;
                counter.IsCalled = true;
            };
        });
    }

    private static byte[] EncodeAllocation(int kind, ulong id, long reserved, bool isCalled)
    {
        var writer = new DatabaseKeyWriter().AppendInt32(kind).AppendInt64((long)id).AppendInt64(reserved);
        if (kind == sequenceCounterRecordKind) { writer.AppendBoolean(isCalled); }
        return writer.ToArray();
    }

    private static Int128 RecoverAllocation(long reserved, long increment, bool isCalled)
        => (Int128)reserved + (isCalled ? increment : 0);
}
