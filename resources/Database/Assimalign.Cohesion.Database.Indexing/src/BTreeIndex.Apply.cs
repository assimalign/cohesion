using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    private async ValueTask AcquireKeyLocksAsync(TransactionContext transaction,
        BTreeChangeSet changes, int start, int limit, CancellationToken cancellationToken)
    {
        if (!IsUnique || _lockManager is null) { return; }

        IndexKey previous = default;
        for (int i = start; i < limit; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = changes.GetKey(changes.NumberAt(i));
            if (i != start && key.Equals(previous)) { continue; }
            await _lockManager.AcquireAsync(transaction.Sequence,
                LockResource.Entry(_objectId, key.Hash()), LockMode.Exclusive, cancellationToken)
                .ConfigureAwait(false);
            previous = key;
        }
    }

    /// <summary>
    /// Applies a range in sorted order with the effect of deleting before inserting.
    /// The range ends after the last group it touches. A group is one key in a unique
    /// tree and one key and reference in any other tree.
    /// </summary>
    /// <remarks>
    /// Leave the set unchanged during and between calls. Use <see cref="BTreeChangeSet.NumberAt"/>
    /// to read results for the returned range by original change number.
    /// Hold the same row locks as for individual changes. The tree takes this range's unique
    /// key locks in key order before changing a page and releases its latch between leaves.
    /// As for InsertAsync, take key locks before entering an engine's apply gate because
    /// waiting inside it blocks every writer.
    /// A uniqueness error names the first refused key in key order. Any failure can leave
    /// partial changes. Roll back this bracket before retrying the same range. Earlier
    /// committed brackets stand.
    /// </remarks>
    /// <param name="transaction">The transaction whose statement owns the storage bracket.</param>
    /// <param name="changes">The complete set of changes for this tree.</param>
    /// <param name="start">The first sorted position, or the set size for an empty range.</param>
    /// <param name="count">The minimum number to apply, capped by the remaining changes.</param>
    /// <param name="heldSnapshot">A fixed snapshot that later reads will reuse, if any.</param>
    /// <param name="cancellationToken">Cancels while locking and between leaves.</param>
    /// <returns>The next sorted position, or the set size when finished.</returns>
    /// <exception cref="ArgumentNullException">The transaction or set is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The start is outside the set or
    /// the count is below one.</exception>
    /// <exception cref="ArgumentException">The start lies inside a group.</exception>
    /// <exception cref="IndexUniqueViolationException">A unique key is live, or another
    /// writer deleted an entry still visible to the held snapshot.</exception>
    /// <exception cref="IndexException">An entry identity already exists.</exception>
    /// <exception cref="TransactionDeadlockException">The key locks would deadlock.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public async ValueTask<int> ApplyAsync(TransactionContext transaction,
        BTreeChangeSet changes, int start, int count,
        TransactionSnapshot? heldSnapshot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)start, (uint)changes.Count,
            nameof(start));
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        if (start == changes.Count) { return start; }
        cancellationToken.ThrowIfCancellationRequested();
        changes.Sort();
        if (start > 0 && changes.SameGroup(start, IsUnique))
        {
            throw new ArgumentException(ErrorMessages.ChangeGroupStart, nameof(start));
        }
        int limit = start + Math.Min(count, changes.Count - start);
        while (limit < changes.Count && changes.SameGroup(limit, IsUnique)) { limit++; }

        await AcquireKeyLocksAsync(transaction, changes, start, limit, cancellationToken)
            .ConfigureAwait(false);
        var bracket = _transactionSource(transaction);
        int delete = Next(changes, start, limit, delete: true);
        int insert = Next(changes, start, limit, delete: false);
        var bound = IsUnique && insert < limit
            ? _pruneBound?.Invoke() ?? TransactionSequence.None
            : TransactionSequence.None;
        while (delete < limit || insert < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _latch.EnterWrite();
            try
            {
                ApplyLeaf(bracket, transaction.Sequence.Value, changes, limit, bound,
                    heldSnapshot, ref delete, ref insert, cancellationToken);
            }
            finally { _latch.ExitWrite(); }

            if (delete < limit || insert < limit)
            {
                changes.BetweenLeaves?.Invoke();
            }
        }
        return limit;
    }

    // Two cursors on the same permutation. A delete only depends on its reference, and
    // uniqueness only on its key. Drain the leaf's deletes before inserting anything.
    private static int Next(BTreeChangeSet changes, int start, int limit, bool delete)
    {
        while (start < limit && changes.Ordered(start).IsDelete != delete) { start++; }
        return start;
    }

    private void ApplyLeaf(StorageTransaction bracket, ulong writer, BTreeChangeSet changes,
        int limit, TransactionSequence bound, TransactionSnapshot? snapshot, ref int delete,
        ref int insert, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ref var first = ref changes.Ordered(Math.Min(delete, insert));
        var key = changes.Key(first);
        var start = first.IsDelete ? BTreeSearchKey.AfterReference(key, first.Reference)
            : BTreeSearchKey.AtEntry(key, first.Reference, writer, first.Step);
        var path = BeginWritePath();
        bool deleteFallback = false;
        using (var pin = DescendToLeaf(start, path))
        {
            long id = (long)pin.Id;
            var leaf = OpenNode(pin.Page.AsBodySpan(), id);
            var upper = CopyUpperFence(path);
            StoragePageHandle? writable = null;
            try
            {
                int lastDeleted = -1;
                while (delete < limit)
                {
                    ref var change = ref changes.Ordered(delete);
                    var bytes = changes.Key(change);
                    var end = BTreeSearchKey.AfterReference(bytes, change.Reference);
                    if (upper is not null && !IsBeforeSeparator(end, upper.AsSearchKey()))
                    { break; }
                    int slot = FindVersion(leaf, leaf.FindLowerBound(end),
                        bytes, change.Reference, 0);
                    if (slot == -1 && leaf.PrevLeaf >= 0)
                    {
                        deleteFallback = true;
                        break;
                    }
                    change.Deleted = null;
                    if (slot >= 0)
                    {
                        EnsureWritableLeaf(bracket, id, ref writable, ref leaf);
                        change.Deleted = leaf.GetVersion(slot);
                        leaf.SetDeleter(slot, writer);
                        lastDeleted = slot;
                    }
                    delete = Next(changes, delete + 1, limit, delete: true);
                }
                if (lastDeleted >= 0) { ReportDelete(leaf, id, lastDeleted, batch: true); }

                while (!deleteFallback)
                {
                    if (insert == limit) { return; }
                    ref var change = ref changes.Ordered(insert);
                    var bytes = changes.Key(change);
                    var position = BTreeSearchKey.AtEntry(bytes, change.Reference,
                        writer, change.Step);
                    if (upper is not null && !IsBeforeSeparator(position, upper.AsSearchKey()))
                    { return; }

                    // AfterReference can fall on the right of a fence even when the new
                    // entry falls on the left. Finish that delete before exposing the new
                    // version. A unique key can also change hands across this fence.
                    if (delete < limit)
                    {
                        ref var pending = ref changes.Ordered(delete);
                        if ((IsUnique || pending.Reference == change.Reference)
                            && changes.Key(pending).SequenceEqual(bytes))
                        {
                            deleteFallback = true;
                            break;
                        }
                    }

                    int needed = BTreeNode.LeafEntrySize(bytes.Length, change.Step,
                        change.PayloadLength);
                    if (needed > leaf.FreeSpace || IsUnique && RunMayContinue(leaf, bytes))
                    { break; }
                    int at = leaf.FindLowerBound(position);
                    if (IsUnique)
                    {
                        var hidden = TransactionSequence.None;
                        at = CheckUniqueEntries(bracket, position, id, ref leaf, at, true,
                            bound, snapshot, ref hidden, token, ref writable);
                        if (hidden != TransactionSequence.None)
                        {
                            throw new IndexUniqueViolationException(Name,
                                new IndexKey(bytes.ToArray()), hidden);
                        }
                    }
                    CheckIdentity(leaf, at, position);
                    EnsureWritableLeaf(bracket, id, ref writable, ref leaf);
                    leaf.InsertLeafEntry(at, bytes, change.Reference, writer, change.Step, 0,
                        changes.Payload(change));
                    insert = Next(changes, insert + 1, limit, delete: false);
                }
            }
            finally
            {
                writable?.MarkDirty();
                writable?.Dispose();
            }
        }

        // Release the pins first. An ordinary change can need the neighboring leaves,
        // compact the leaf or split all the way up to the fixed root.
        if (deleteFallback)
        {
            ref var change = ref changes.Ordered(delete);
            change.Deleted = DeleteCore(bracket, changes.Key(change), change.Reference,
                writer, batch: true);
            delete = Next(changes, delete + 1, limit, delete: true);
        }
        else
        {
            ref var change = ref changes.Ordered(insert);
            InsertCore(bracket, changes.Key(change), change.Reference, writer, change.Step, 0,
                changes.Payload(change), IsUnique, bound, token, prune: true, snapshot);
            insert = Next(changes, insert + 1, limit, delete: false);
        }
    }

    private static bool RunMayContinue(in BTreeNode leaf, ReadOnlySpan<byte> key)
        => leaf.PrevLeaf >= 0 && (leaf.EntryCount == 0
                || leaf.GetKey(0).SequenceCompareTo(key) >= 0)
            || leaf.NextLeaf >= 0 && (leaf.EntryCount == 0
                || leaf.GetKey(leaf.EntryCount - 1).SequenceCompareTo(key) <= 0);
}
