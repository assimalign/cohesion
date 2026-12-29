using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Internal;

/// <summary>
/// Publishes committed totals. A commit can leave the manager's active set before its
/// caller resumes. Keep its delta available across that interval so a fresh snapshot
/// agrees with the primary tree even if two commits return in the opposite order.
/// </summary>
[DebuggerDisplay("KeyValueStatistics")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class KeyValueStatistics
{
    private readonly ConcurrentDictionary<TransactionContext, (long Entries, long Bytes)> _committing = new();
    private long _entries;
    private long _bytes;
    private int _pending;
    private int _publishing;
    private long _generation;

    internal KeyValueStatistics((long Entries, long Bytes) recovered)
    {
        (_entries, _bytes) = recovered;
    }

    internal ValueTask CommitAsync(TransactionCoordinator coordinator, TransactionContext context,
        (long Entries, long Bytes) delta)
    {
        return delta == default
            ? coordinator.CommitAsync(context)
            : CommitChangesAsync(coordinator, context, delta);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask CommitChangesAsync(TransactionCoordinator coordinator, TransactionContext context,
        (long Entries, long Bytes) delta)
    {
        _committing.TryAdd(context, delta);
        Interlocked.Increment(ref _pending);
        try
        {
            await coordinator.CommitAsync(context).ConfigureAwait(false);
        }
        finally
        {
            // Publishers can overlap. Only a reader must retry if it crosses a transfer
            // from the committing set to the two totals. No lock spans WAL or durability.
            Interlocked.Increment(ref _publishing);
            if (context.State == TransactionState.Committed)
            {
                Interlocked.Add(ref _entries, delta.Entries);
                Interlocked.Add(ref _bytes, delta.Bytes);
            }
            _committing.TryRemove(context, out _);
            Interlocked.Increment(ref _generation);
            Interlocked.Decrement(ref _publishing);
            Interlocked.Decrement(ref _pending);
        }
    }

    internal (long Entries, long Bytes) Capture(TransactionContext reader, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long generation = Volatile.Read(ref _generation);
            // With no commit in flight, the totals already are a fresh snapshot.
            // Avoid both a second manager snapshot and a dictionary walk in this case.
            var snapshot = Volatile.Read(ref _pending) == 0 ? null : reader.CaptureCommittedSnapshot();
            long entries = Volatile.Read(ref _entries);
            long bytes = Volatile.Read(ref _bytes);

            // Only overlapping commit calls can straddle the visibility boundary.
            // An active writer, including one waiting for fsync, stays invisible.
            if (snapshot is not null && !TryIncludeVisible(snapshot, ref entries, ref bytes)) { continue; }

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _publishing) == 0 && generation == Volatile.Read(ref _generation))
            {
                return (entries, bytes);
            }
        }
    }

    private bool TryIncludeVisible(TransactionSnapshot snapshot, ref long entries, ref long bytes)
    {
        foreach (var (writer, delta) in _committing)
        {
            if (!snapshot.IsVisible(writer.Sequence)) { continue; }
            // The manager removes the active sequence just before setting its outcome.
            if (writer.State == TransactionState.Active) { return false; }
            if (writer.State == TransactionState.Committed)
            {
                entries += delta.Entries;
                bytes += delta.Bytes;
            }
        }
        return true;
    }

    private sealed class DebugView
    {
        public DebugView(KeyValueStatistics value) { _ = value; }
    }
}
