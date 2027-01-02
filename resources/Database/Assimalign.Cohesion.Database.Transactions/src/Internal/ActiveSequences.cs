using System;
using System.Diagnostics;
using System.Threading;

namespace Assimalign.Cohesion.Database.Transactions.Internal;

/// <summary>
/// The sequences of the active transactions a snapshot must not see, in ascending order: what a
/// snapshot copies to know which writers were in flight when it was captured.
/// </summary>
/// <remarks>
/// <para>
/// Guarded by the transaction manager's lock. The sequences of one manager ascend, so an entry is
/// appended, and the transactions that end first are the youngest, so a removal moves few entries.
/// </para>
/// <para>
/// A copy is immutable and is handed to every snapshot captured until the next change, as
/// PostgreSQL reuses a snapshot while no transaction with an id has completed
/// (<c>src/backend/storage/ipc/procarray.c</c>, <c>GetSnapshotDataReuse</c>). Nobody tests the
/// sequence of a plain snapshot pin for visibility, so it is not listed and neither its begin nor its
/// end is a change. A visibility marker is listed.
/// </para>
/// </remarks>
[DebuggerDisplay("Count = {Count}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ActiveSequences
{
    private const int initialCapacity = 16;

    private ulong[] _sequences = new ulong[initialCapacity];
    private int _count;

    // The copy the snapshots captured since the last change share, or null when none was taken.
    private ulong[]? _copy;

    // That copy with the snapshot bound that goes with it, for captures that do not take the lock.
    private ActiveWriters? _published;

    /// <summary>
    /// Gets the number of sequences listed.
    /// </summary>
    public int Count => _count;

    /// <summary>
    /// Lists a transaction that begins.
    /// </summary>
    internal void Add(ulong sequence)
    {
        if (_count == _sequences.Length)
        {
            Array.Resize(ref _sequences, _count * 2);
        }

        int place = _count;

        if (place != 0 && _sequences[place - 1] >= sequence)
        {
            // Only an external allocator that hands out sequences out of order gets here.
            place = Array.BinarySearch(_sequences, 0, _count, sequence);

            if (place >= 0)
            {
                return;
            }

            place = ~place;
            Array.Copy(_sequences, place, _sequences, place + 1, _count - place);
        }

        _sequences[place] = sequence;
        _count++;
        _copy = null;
        Withdraw();
    }

    /// <summary>
    /// Takes a transaction that ended off the list.
    /// </summary>
    internal void Remove(ulong sequence)
    {
        int place = _count != 0 && _sequences[_count - 1] == sequence
            ? _count - 1
            : Array.BinarySearch(_sequences, 0, _count, sequence);

        if (place < 0)
        {
            return;
        }

        _count--;
        Array.Copy(_sequences, place + 1, _sequences, place, _count - place);
        _copy = null;
        Withdraw();
    }

    /// <summary>
    /// Gets the sequences listed now, in ascending order. The array is shared: nobody writes to it.
    /// </summary>
    internal ulong[] Capture() => _copy ??= _count == 0 ? [] : _sequences.AsSpan(0, _count).ToArray();

    /// <summary>
    /// Gets the sequences and the bound published since the last change, without the lock, or null
    /// when no capture published them yet.
    /// </summary>
    internal ActiveWriters? Published => Volatile.Read(ref _published);

    // Force captures through the manager lock while an engine publishes a committed image.
    internal void Withdraw() => Volatile.Write(ref _published, null);

    /// <summary>
    /// Publishes the sequences listed now with the next sequence, for the captures that follow
    /// until the list changes.
    /// </summary>
    internal ActiveWriters Publish(ulong next)
    {
        var writers = new ActiveWriters(Capture(), next);
        Volatile.Write(ref _published, writers);
        return writers;
    }

    private sealed class DebugView
    {
        private readonly ActiveSequences _target;

        public DebugView(ActiveSequences value)
        {
            _target = value;
        }

        public int Count => _target.Count;
    }
}
