using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>
/// A page-backed hierarchical navigable small-world graph of versioned dense vectors.
/// </summary>
[DebuggerDisplay("{Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed partial class HnswIndex
{
    internal const int DefaultEfSearch = 200;

    private readonly BTreeIndexManagerOptions _options;
    private readonly HnswGraph _graph;

    internal HnswUndoBinding UndoBinding { get; }

    internal HnswIndex(BTreeIndexManagerOptions options, HnswPages pages)
    {
        _options = options;
        UndoBinding = new HnswUndoBinding(this);
        Pages = pages;
        _graph = new HnswGraph(pages);
    }

    internal HnswPages Pages { get; }
    internal StoragePageLatch Latch => Pages.Latch;
    internal HnswIndexRegistration Registration => Pages.Registration;
    internal Action<HnswWork>? WorkMeasuredForTest { get; set; }

    /// <summary>
    /// Gets the catalog name of the graph.
    /// </summary>
    public string Name => Registration.Name;

    /// <summary>
    /// Finds up to k neighbors visible to the supplied snapshot, in distance and unsigned reference order.
    /// </summary>
    /// <param name="snapshot">The caller's pinned statement snapshot.</param>
    /// <param name="query">A vector with the index dimension.</param>
    /// <param name="k">Maximum number of results. Zero returns empty.</param>
    /// <param name="efSearch">Base-layer search breadth, from 1 through 4,096. Defaults to 200.</param>
    /// <param name="cancellationToken">Cancels latch acquisition or traversal.</param>
    /// <returns>Owned memory containing <see cref="VectorMatch"/> values. A bounded search can return fewer than k.</returns>
    /// <exception cref="IndexException">The query has a different dimension (CK02005).</exception>
    /// <exception cref="IndexCorruptionException">A graph page read during traversal is damaged.</exception>
    /// <exception cref="ArgumentOutOfRangeException">k is negative or the search breadth is outside its range.</exception>
    /// <exception cref="ArgumentNullException">The query or snapshot is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ReadOnlyMemory<VectorMatch> Search(TransactionSnapshot snapshot, DatabaseVector query,
        int k, int efSearch = DefaultEfSearch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateVector(query);
        ArgumentOutOfRangeException.ThrowIfNegative(k);
        ArgumentOutOfRangeException.ThrowIfLessThan(efSearch, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(efSearch, 4096);
        cancellationToken.ThrowIfCancellationRequested();
        if (k == 0) { return default; }
        Latch.EnterRead(cancellationToken);
        try
        {
            var result = _graph.Search(query, Math.Min(k, efSearch), efSearch, snapshot, cancellationToken, out var work);
            WorkMeasuredForTest?.Invoke(work);
            return result;
        }
        finally { Latch.ExitRead(); }
    }

    /// <summary>
    /// Inserts a vector in the transaction's paired physical statement bracket.
    /// </summary>
    /// <param name="transaction">The logical writer.</param>
    /// <param name="entryReference">The model's opaque reference.</param>
    /// <param name="vector">The vector to index.</param>
    /// <param name="cancellationToken">Cancels latch acquisition or linking.</param>
    /// <returns>A receipt to enlist for logical undo.</returns>
    /// <exception cref="IndexException">The dimension differs or the reference has a conflicting version.</exception>
    /// <exception cref="ArgumentNullException">The transaction or vector is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The snapshot owner is zero.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<HnswUndo> InsertAsync(TransactionContext transaction, ulong entryReference, DatabaseVector vector,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return InsertAsync(_options.TransactionSource(transaction), transaction.Snapshot, entryReference, vector, cancellationToken);
    }

    /// <summary>
    /// Inserts a vector in a caller-owned bracket. Roll back the bracket on failure.
    /// </summary>
    /// <param name="bracket">The physical statement bracket.</param>
    /// <param name="snapshot">The pinned writer snapshot.</param>
    /// <param name="entryReference">The model's opaque reference.</param>
    /// <param name="vector">The vector to index.</param>
    /// <param name="cancellationToken">Cancels latch acquisition or linking.</param>
    /// <returns>A receipt to enlist for logical undo.</returns>
    /// <exception cref="IndexException">The dimension differs or the reference has a conflicting version.</exception>
    /// <exception cref="ArgumentNullException">The bracket, snapshot or vector is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The snapshot owner is zero.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<HnswUndo> InsertAsync(StorageTransaction bracket, TransactionSnapshot snapshot, ulong entryReference,
        DatabaseVector vector, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bracket);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfZero(snapshot.Owner.Value);
        ValidateVector(vector);
        cancellationToken.ThrowIfCancellationRequested();
        Latch.EnterWrite();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var walk = Pages.ClaimWrite(bracket);
            ulong? bound = walk.Started ? walk.Bound : null;
            long previous = Pages.ReadLatest(entryReference);
            if (previous != 0)
            {
                var state = Pages.ReadState(previous);
                if (!state.Tombstone && (state.Deleter == 0 || !snapshot.IsVisible(new(state.Deleter))))
                { throw new IndexException(ErrorMessages.HnswConflict); }
                // The walk removes that version and does not come to this element.
                if (bound is { } dead && HnswPages.ExcludeFromRepair(state.Tombstone, state.Deleter, dead)) { previous = 0; }
            }

            int level = HnswGraph.AssignLevel(entryReference, Pages.M);
            long element = Pages.Allocate(bracket, entryReference, snapshot.Owner.Value, vector, level, previous);
            var work = _graph.Link(bracket, element, entryReference, vector, level, bound, cancellationToken);
            Pages.SetLatest(bracket, entryReference, element);
            if (walk.Started) { Pages.Follow(bracket, walk, element, level); }
            _elementCount++;
            _walkedElements++;
            WorkMeasuredForTest?.Invoke(work);
            return new(new HnswUndo(this, entryReference, snapshot.Owner.Value, true, element, 0));
        }
        finally { Latch.ExitWrite(); }
    }

    /// <summary>
    /// Marks a visible live vector deleted in the transaction's paired bracket.
    /// </summary>
    /// <param name="transaction">The logical writer.</param>
    /// <param name="entryReference">The model's opaque reference.</param>
    /// <param name="cancellationToken">Cancels before mutation.</param>
    /// <returns>A receipt to enlist for logical undo.</returns>
    /// <exception cref="IndexException">The latest version is absent, deleted or invisible.</exception>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The snapshot owner is zero.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<HnswUndo> DeleteAsync(TransactionContext transaction, ulong entryReference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return DeleteAsync(_options.TransactionSource(transaction), transaction.Snapshot, entryReference, cancellationToken);
    }

    /// <summary>
    /// Marks a visible live vector deleted in a caller-owned bracket. Roll back the bracket on failure.
    /// </summary>
    /// <param name="bracket">The physical statement bracket.</param>
    /// <param name="snapshot">The pinned writer snapshot.</param>
    /// <param name="entryReference">The model's opaque reference.</param>
    /// <param name="cancellationToken">Cancels before mutation.</param>
    /// <returns>A receipt to enlist for logical undo.</returns>
    /// <exception cref="IndexException">The latest version is absent, deleted or invisible.</exception>
    /// <exception cref="ArgumentNullException">The bracket or snapshot is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The snapshot owner is zero.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<HnswUndo> DeleteAsync(StorageTransaction bracket, TransactionSnapshot snapshot, ulong entryReference,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bracket);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfZero(snapshot.Owner.Value);
        cancellationToken.ThrowIfCancellationRequested();
        Latch.EnterWrite();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Pages.ClaimWrite(bracket);
            long element = Pages.ReadLatest(entryReference);
            if (element == 0) { throw new IndexException(ErrorMessages.HnswConflict); }
            var state = Pages.ReadState(element);
            if (state.Tombstone || state.Deleter != 0 || (state.Writer != 0 && !snapshot.IsVisible(new(state.Writer))))
            { throw new IndexException(ErrorMessages.HnswConflict); }

            ulong ordinal = checked(state.DeleteOrdinal + 1);
            Pages.SetStamps(bracket, element, state.Writer, snapshot.Owner.Value, false, ordinal);
            Pages.MarkPrunePending(bracket);
            CountDead(snapshot.Owner.Value);
            return new(new HnswUndo(this, entryReference, snapshot.Owner.Value, false, element, ordinal));
        }
        finally { Latch.ExitWrite(); }
    }

    /// <summary>
    /// Reverses a committed statement receipt while its logical writer still holds ownership.
    /// </summary>
    /// <param name="bracket">The undo bracket. Apply receipts in reverse statement order.</param>
    /// <param name="undo">Receipt for this physical structure.</param>
    /// <param name="cancellationToken">Cancels before mutation.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="IndexException">The receipt belongs to a different graph.</exception>
    /// <exception cref="ArgumentNullException">The bracket or receipt is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask UndoAsync(StorageTransaction bracket, HnswUndo undo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bracket);
        ArgumentNullException.ThrowIfNull(undo);
        if (!ReferenceEquals(undo.Latch, Latch)) { throw new IndexException(ErrorMessages.HnswUndoMismatch); }
        cancellationToken.ThrowIfCancellationRequested();
        Latch.EnterWrite();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Pages.ClaimWrite(bracket).Best == undo.Element && undo.Inserted) { Pages.ClaimMutation(bracket); }
            if (!Pages.TryReadReceiptState(undo.Element, undo.Reference, out var state) || state.Tombstone) { return default; }
            if (undo.Inserted && state.Writer == undo.Sequence)
            {
                Discard(bracket, undo.Element, state.Reference, state.PreviousVersion, state.Writer);
                CountDead(state.Writer);
            }
            else if (!undo.Inserted && state.Deleter == undo.Sequence && state.DeleteOrdinal == undo.DeleteOrdinal)
            {
                Pages.SetStamps(bracket, undo.Element, state.Writer, 0, false, state.DeleteOrdinal);
            }
            return default;
        }
        finally { Latch.ExitWrite(); }
    }

    // Before the first walk the pages of the index bound its elements.
    private void CountDead(ulong writer)
        => _options.PruneQueue?.AddDead(Registration.OwnerId, Name, writer, _elementCount ?? Pages.MaximumElementCount);

    private void Discard(StorageTransaction bracket, long element, ulong reference, long previous, ulong writer = 0)
    {
        Pages.SetStamps(bracket, element, writer, 0, true, 0);
        Pages.MarkPrunePending(bracket);
        if (Pages.ReadLatest(reference) == element) { Pages.SetLatest(bracket, reference, previous); }
    }

    private void ValidateVector(DatabaseVector vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        if (vector.Dimension != Pages.Dimension)
        {
            throw new IndexException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.VectorDimensionMismatch,
                vector.Dimension, Pages.Dimension));
        }
    }

    private sealed class DebugView
    {
        private readonly HnswIndex _target;
        public DebugView(HnswIndex value) { _target = value; }
        public string Name => _target.Name;
    }
}
