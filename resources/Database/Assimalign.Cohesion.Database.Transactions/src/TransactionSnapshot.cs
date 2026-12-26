using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Transactions;

/// <summary>
/// An immutable MVCC visibility snapshot: the view of committed transaction state
/// a transaction (or statement) reads through.
/// </summary>
/// <remarks>
/// A snapshot captures the oldest sequence still in-flight when it was taken
/// (<see cref="Minimum"/>), the next sequence to be assigned (<see cref="Maximum"/>),
/// and the set of sequences that were active (begun but not committed) at capture time.
/// A row version written by sequence <c>x</c> is visible when <c>x</c> committed before
/// the snapshot was taken — that is, <c>x &lt; Maximum</c> and <c>x</c> is not in the
/// active set. The snapshot owner always sees its own writes.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("TransactionSnapshot")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Transactions.TransactionSnapshot.DebugView))]
public sealed class TransactionSnapshot
{
    // Ascending, and shared by every snapshot captured while no writer begins or ends.
    private readonly ulong[] _active;

    /// <summary>
    /// Initializes a new <see cref="TransactionSnapshot"/>.
    /// </summary>
    /// <param name="owner">The sequence of the transaction that owns this snapshot.</param>
    /// <param name="minimum">The oldest sequence that was still active when the snapshot was taken.</param>
    /// <param name="maximum">The next sequence that had not yet been assigned when the snapshot was taken.</param>
    /// <param name="active">The sequences active (begun, not committed) when the snapshot was taken.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="minimum"/> is greater than <paramref name="maximum"/>.</exception>
    public TransactionSnapshot(
        TransactionSequence owner,
        TransactionSequence minimum,
        TransactionSequence maximum,
        IEnumerable<TransactionSequence> active)
    {
        if (minimum > maximum)
        {
            throw new ArgumentException(ErrorMessages.TransactionSnapshotArgument, nameof(minimum));
        }
        ArgumentNullException.ThrowIfNull(active);

        Owner = owner;
        Minimum = minimum;
        Maximum = maximum;

        var sequences = new List<ulong>();
        foreach (var sequence in active)
        {
            sequences.Add(sequence.Value);
        }
        sequences.Sort();
        _active = [.. sequences];
    }

    private TransactionSnapshot(TransactionSequence owner, TransactionSequence minimum, TransactionSequence maximum, ulong[] active)
    {
        Owner = owner;
        Minimum = minimum;
        Maximum = maximum;
        _active = active;
    }

    /// <summary>
    /// Gets the sequence of the transaction that owns this snapshot.
    /// </summary>
    public TransactionSequence Owner { get; }

    /// <summary>
    /// Gets the oldest sequence that was still active when the snapshot was taken.
    /// Every version written by a sequence below this bound is decided (committed or aborted).
    /// </summary>
    public TransactionSequence Minimum { get; }

    /// <summary>
    /// Gets the next sequence that had not yet been assigned when the snapshot was taken.
    /// Versions written at or above this bound are never visible.
    /// </summary>
    public TransactionSequence Maximum { get; }

    /// <summary>
    /// Creates the snapshot a transaction manager captures.
    /// </summary>
    /// <param name="owner">The sequence of the transaction that owns this snapshot.</param>
    /// <param name="minimum">The oldest sequence that was still active when the snapshot was taken.</param>
    /// <param name="maximum">The next sequence that had not yet been assigned when the snapshot was taken.</param>
    /// <param name="active">The active sequences in ascending order. The array is kept, so nobody writes to it again.</param>
    internal static TransactionSnapshot Capture(TransactionSequence owner, TransactionSequence minimum, TransactionSequence maximum, ulong[] active) => new(owner, minimum, maximum, active);

    /// <summary>
    /// Determines whether a row version written by the specified transaction sequence
    /// is visible through this snapshot.
    /// </summary>
    /// <param name="writer">The sequence of the transaction that wrote the version.</param>
    /// <returns>True when the version is visible to the snapshot owner; otherwise false.</returns>
    public bool IsVisible(TransactionSequence writer)
    {
        // A transaction always sees its own writes.
        if (writer == Owner)
        {
            return true;
        }
        // Written after the snapshot was taken.
        if (writer >= Maximum)
        {
            return false;
        }
        // Below the minimum every transaction is decided; between minimum and
        // maximum the writer is visible only if it was not still in flight.
        if (writer < Minimum)
        {
            return true;
        }
        return Array.BinarySearch(_active, writer.Value) < 0;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Transactions.TransactionSnapshot _target;

        public DebugView(global::Assimalign.Cohesion.Database.Transactions.TransactionSnapshot value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Transactions.TransactionSequence Owner => _target.Owner;
        public global::Assimalign.Cohesion.Database.Transactions.TransactionSequence Minimum => _target.Minimum;
        public global::Assimalign.Cohesion.Database.Transactions.TransactionSequence Maximum => _target.Maximum;
    }
}
