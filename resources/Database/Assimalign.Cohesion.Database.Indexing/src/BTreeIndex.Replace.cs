using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    // Only used under the write latch. Keep the ancestor slots in case the new entry splits.
    private List<PathEntry>? _replacePath;

    /// <summary>
    /// Tombstones a live row and inserts its next version under the same key.
    /// </summary>
    /// <remarks>
    /// The caller holds the row lock through transaction completion. A replacement
    /// leaves the same row occupying the key on commit or rollback, so it needs
    /// neither a key lock nor another uniqueness check. Record the tombstone first
    /// and the creation second for logical undo.
    /// </remarks>
    /// <param name="transaction">The writer of the new version.</param>
    /// <param name="key">The unchanged key.</param>
    /// <param name="entryReference">The unchanged row number.</param>
    /// <param name="step">The step of the new row version.</param>
    /// <param name="payload">The new payload, copied during this call.</param>
    /// <param name="cancellationToken">Cancels before publication.</param>
    /// <returns>The version replaced.</returns>
    /// <exception cref="ArgumentNullException">The transaction is null.</exception>
    /// <exception cref="IndexException">The key or payload exceeds its limit, the row has
    /// no live version under the key, or the new identity exists.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    public ValueTask<BTreeEntryVersion> ReplaceAsync(TransactionContext transaction, IndexKey key,
        ulong entryReference, uint step, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ValidateEntry(key.Length, payload.Length);
        cancellationToken.ThrowIfCancellationRequested();
        var bracket = _transactionSource(transaction);
        var position = BTreeSearchKey.AtEntry(key.Encoded.Span, entryReference, transaction.Sequence.Value, step);
        _latch.EnterWrite();
        try
        {
            return new(ReplaceCore(bracket, position, payload.Span, cancellationToken));
        }
        finally { _latch.ExitWrite(); }
    }

    private BTreeEntryVersion ReplaceCore(StorageTransaction bracket, in BTreeSearchKey position,
        ReadOnlySpan<byte> payload, CancellationToken cancellationToken)
    {
        var path = _replacePath ??= new List<PathEntry>();
        path.Clear();
        int at, old;
        long id, oldId;
        using (var handle = DescendToLeaf(position, path))
        {
            id = (long)handle.Id;
            var leaf = OpenNode(handle.Page.AsBodySpan(), id);
            at = leaf.FindLowerBound(position);
            CheckIdentity(leaf, at, position);
            oldId = id;
            old = FindSource(leaf, at, position, ref oldId, cancellationToken);
            if (old < 0) { throw new IndexException(ErrorMessages.MissingLiveEntry); }
        }

        // Claim both existing leaves before changing either. A split also claims the
        // neighbor and parents before publishing. Keep the old pin through publication.
        using var target = _storage.OpenPageForWrite(bracket, (PageId)id, _latch);
        using var other = oldId == id ? null : _storage.OpenPageForWrite(bracket, (PageId)oldId, _latch);
        var node = OpenNode(target.Page.AsBodySpan(), id);
        var source = other is null ? node : OpenNode(other.Page.AsBodySpan(), oldId);
        var version = source.GetVersion(old);
        int needed = BTreeNode.LeafEntrySize(position.Key.Length, position.Step, payload.Length);
        cancellationToken.ThrowIfCancellationRequested();

        if (needed > node.FreeSpace)
        {
            int available = node.FreeSpace + node.OrphanedLeafBytes;
            int sameLeafSlot = other is null ? old : -1;
            if (needed <= available || _pruneBound is not null &&
                PruneFullLeaf(node, needed, _pruneBound().Value, ref at, ref sameLeafSlot))
            {
                CompactLeaf(node);
                if (other is null) { old = sameLeafSlot; }
            }
            else
            {
                // Resolve the other stamp before publication. No directory read, pin
                // or cancellation point may intervene between the two changes.
                var stamp = other is null ? default : source.DeleterBytes(old);
                SplitLeaf(bracket, path, target, at, position, 0, payload, cancellationToken,
                    tombstone: other is null ? old : -1);
                if (other is null) { return version; }
                BinaryPrimitives.WriteUInt64LittleEndian(stamp, position.Writer);
                other.MarkDirty();
                ReportDelete(source, oldId, old);
                return version;
            }
        }

        // The stamp goes first while the directory still names its original slot.
        source.SetDeleter(old, position.Writer);
        node.InsertLeafEntry(at, position.Key, position.EntryReference, position.Writer, position.Step, 0, payload);
        target.MarkDirty();
        other?.MarkDirty();
        ReportDelete(source, oldId, other is null && old >= at ? old + 1 : old);
        return version;
    }

    // Usually the new slot follows the entire run. With a lower writer number the
    // run can extend to its right. Find its end along the chain, then search back.
    private int FindSource(in BTreeNode leaf, int at, in BTreeSearchKey position, ref long id,
        CancellationToken cancellationToken)
    {
        var key = position.Key;
        ulong reference = position.EntryReference;
        int limit = at;
        if (at < leaf.EntryCount && leaf.GetEntryReference(at) == reference && leaf.GetKey(at).SequenceEqual(key))
        {
            limit = leaf.FindLowerBound(BTreeSearchKey.AfterReference(key, reference));
        }

        if (limit == leaf.EntryCount && leaf.NextLeaf >= 0)
        {
            var end = BTreeSearchKey.AfterReference(key, reference);
            long start = id;
            long next = leaf.NextLeaf;
            while (next >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = _storage.PageManager.GetPage((PageId)next);
                var neighbor = OpenNode(handle.Page.AsBodySpan(), next);
                if (neighbor.EntryCount != 0 && neighbor.CompareToEntry(end, 0) <= 0) { break; }
                id = next;
                if (neighbor.FindLowerBound(end) < neighbor.EntryCount || neighbor.NextLeaf < 0) { break; }
                next = neighbor.NextLeaf;
            }
            if (id != start) { return FindVersionBackward(key, reference, 0, ref id, out int slot) ? slot : -1; }
        }

        int old = FindVersion(leaf, limit, key, reference, 0);
        if (old != -1) { return old; }
        id = leaf.PrevLeaf;
        return FindVersionBackward(key, reference, 0, ref id, out old) ? old : -1;
    }
}
