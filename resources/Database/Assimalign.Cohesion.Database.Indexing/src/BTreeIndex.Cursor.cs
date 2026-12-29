using System;
using System.Buffers.Binary;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Separator = Assimalign.Cohesion.Database.Indexing.Internal.BTreeEntryOrder.Separator;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    // Descend once, then walk the chain under the same latch. No page position
    // survives the hold, even when a rollback or a prune frees the last leaf.
    internal void ReadCursorBatch(BTreeCursor cursor, CancellationToken cancellationToken)
    {
        _latch.EnterRead(cancellationToken);
        try
        {
            bool reverse = cursor.Reverse;
            var range = cursor.Range;
            var continuation = cursor.Continuation;
            var boundary = cursor.Boundary;
            var bound = reverse ? range.End : range.Start;
            bool bounded = bound.HasValue || continuation.HasValue || boundary is not null;
            ReadOnlySpan<byte> boundKey = bound.HasValue ? bound.Value.Encoded.Span : default;
            var position = boundary is not null ? boundary.AsSearchKey() : continuation is { } last
                ? BTreeSearchKey.AtEntry(last.Key.Span, last.EntryReference, last.Writer, last.Step)
                : (reverse ? range.IsEndInclusive : !range.IsStartInclusive)
                    ? BTreeSearchKey.AfterKey(boundKey) : BTreeSearchKey.AtKey(boundKey);

            DescentStarted?.Invoke();
            long page = RootPageId;
            (long PageId, int Slot)? fence = null;
            bool descending = true;
            int limit = cursor.ReadLimit;
            int examined = 0, bytes = 0;
            int step = reverse ? -1 : 1;
            bool hasEnd = (reverse ? range.Start : range.End).HasValue;
            bool lookAhead = false;
            long previous = -1;
            while (page >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = _storage.PageManager.GetPage((PageId)page);
                cursor.PagesVisited++;
                var node = OpenNode(handle.Page.AsBodySpan(), page);
                int count = node.EntryCount;
                if (descending && !node.IsLeaf)
                {
                    int slot = bounded ? node.FindChildSlot(position) : reverse ? count - 1 : -1;
                    // Reverse positions are exclusive, including copied fences.
                    if (bounded && reverse && slot >= 0 && node.CompareToSeparator(position, slot) == 0) { slot--; }
                    int edge = reverse ? slot : slot + 1;
                    if (edge >= 0 && edge < count) { fence = (page, edge); }
                    page = node.GetChildAt(slot);
                    continue;
                }

                if (lookAhead)
                {
                    cursor.Completed = count > 0 && IsPastEnd(node.GetKey(reverse ? count - 1 : 0), range, reverse);
                    return;
                }

                if (count == 0)
                {
                    // Undo can leave a whole chain empty. Cross one fence per hold.
                    if (previous >= 0)
                    {
                        if (cursor.Continuation.HasValue) { return; }
                        using var prior = _storage.PageManager.GetPage((PageId)previous);
                        cursor.PagesVisited++;
                        var leaf = OpenNode(prior.Page.AsBodySpan(), previous);
                        RememberInvisible(cursor, leaf, reverse ? 0 : leaf.EntryCount - 1);
                    }
                    else
                    {
                        cursor.Continuation = null;
                        cursor.Boundary = fence.HasValue ? CopyFence(fence.Value) : null;
                        if (fence.HasValue) { cursor.PagesVisited++; }
                        cursor.Completed = !fence.HasValue;
                    }
                    return;
                }

                int start = reverse ? count - 1 : 0;
                if (descending && bounded)
                {
                    // A continuing whole-leaf scan normally lands on its final entry.
                    int edge = reverse ? 0 : count - 1;
                    if (continuation.HasValue && limit == int.MaxValue && node.CompareToEntry(position, edge) == 0)
                    {
                        descending = false;
                        page = reverse ? node.PrevLeaf : node.NextLeaf;
                        continue;
                    }
                    start = node.FindLowerBound(position);
                    if (reverse) { start--; }
                    else if (continuation.HasValue && start < count && node.CompareToEntry(position, start) == 0) { start++; }
                }
                descending = false;
                long next = reverse ? node.PrevLeaf : node.NextLeaf;
                if ((uint)start >= count)
                {
                    // The continuation exhausted this leaf. Its neighbor is still
                    // protected by this latch, so there is no need to descend again.
                    page = next;
                    continue;
                }

                int end = reverse ? -1 : count;
                int stop = end;
                if (hasEnd)
                {
                    // For a probe the next key often settles the whole range.
                    if (limit == 1 && IsPastEnd(node.GetKey(start), range, reverse))
                    {
                        cursor.Completed = true;
                        return;
                    }
                    if (limit == 1 && start + step != end && IsPastEnd(node.GetKey(start + step), range, reverse))
                    {
                        stop = start + step;
                    }
                    else if (IsPastEnd(node.GetKey(end - step), range, reverse))
                    {
                        var key = (reverse ? range.Start : range.End)!.Value.Encoded.Span;
                        var boundEnd = (reverse ? !range.IsStartInclusive : range.IsEndInclusive)
                            ? BTreeSearchKey.AfterKey(key) : BTreeSearchKey.AtKey(key);
                        stop = node.FindLowerBound(boundEnd) - (reverse ? 1 : 0);
                    }
                    if ((stop - start) * step <= 0)
                    {
                        cursor.Completed = true;
                        return;
                    }
                }

                int index = start;
                bytes += CopyLeaf(cursor, node, ref index, stop, step, limit, examined, cancellationToken);
                int read = (index - start) * step;
                cursor.EntriesExamined += read;
                examined += read;
                cursor.Boundary = null;
                if (index == stop && (stop != end || next < 0))
                {
                    cursor.Completed = true;
                    return;
                }

                // The probe, second batch and test overrides can stop in a leaf.
                // Later batches take the entire in-range part of the final leaf.
                if (cursor.Count == limit || examined >= BTreeCursor.ExaminationLimit ||
                    (cursor.BatchSizeOverride == 0 && bytes >= BTreeCursor.BatchBytes) ||
                    (limit == int.MaxValue && cursor.Count >= BTreeCursor.BatchSize))
                {
                    if (!cursor.Continuation.HasValue) { RememberInvisible(cursor, node, index - step); }
                    if (index != end || !hasEnd) { return; }
                    // A bounded range can finish on this descent even at a leaf
                    // boundary. Drop the current pin before checking the neighbor.
                    lookAhead = true;
                }
                previous = page;
                page = next;
            }
            cursor.Completed = true;
        }
        finally { _latch.ExitRead(); }
    }

    private static void RememberInvisible(BTreeCursor cursor, BTreeNode node, int index)
    {
        var entry = node.GetLeafEntry(index).Position;
        cursor.Continuation = new BTreeCursor.Position(entry.Key.ToArray(), 0, (ushort)entry.Key.Length,
            entry.Step, entry.EntryReference, entry.Writer);
    }

    // Save only offsets while sizing the owned array. No spans into this leaf
    // escape its pin, and even a completely invisible leaf needs no heap storage.
    private static int CopyLeaf(BTreeCursor cursor, BTreeNode node, ref int index, int stop, int step,
        int limit, int examined, CancellationToken cancellationToken)
    {
        // Short batches can also stop partway through a leaf at the examination limit.
        int remaining = (stop - index) * step;
        if (limit != int.MaxValue)
        {
            remaining = Math.Min(remaining, BTreeCursor.ExaminationLimit - examined);
            stop = index + remaining * step;
        }
        int capacity = Math.Min(limit - cursor.Count, remaining);
        Span<(ushort Offset, ushort Key, ushort StepBytes, ushort Payload)> visible =
            stackalloc (ushort, ushort, ushort, ushort)[capacity];
        int count = 0, keyBytes = 0, payloadBytes = 0;
        var snapshot = cursor.Snapshot;
        var body = node.Body;
        ulong previousWriter = 0;
        bool writerVisible = false;
        int slot = index, lastVisible = -1;
        while (slot != stop && count < capacity)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int offset = node.GetLeafOffsets(slot, out int key, out int stepBytes, out int payload);
            var stamps = body.Slice(offset + key + 8, 16);
            ulong writer = BinaryPrimitives.ReadUInt64LittleEndian(stamps);
            // Only check the scan mode on a change of writer or a nonzero deleter.
            if (slot == index || writer != previousWriter)
            {
                writerVisible = snapshot is null || snapshot.IsVisible(new TransactionSequence(writer));
                previousWriter = writer;
            }
            if (writerVisible)
            {
                ulong deleter = BinaryPrimitives.ReadUInt64LittleEndian(stamps[8..]);
                if (deleter == 0 || snapshot is null ||
                    !snapshot.IsVisible(new TransactionSequence(deleter)))
                {
                    visible[count++] = ((ushort)offset, (ushort)key, (ushort)stepBytes, (ushort)payload);
                    lastVisible = slot;
                    keyBytes += key;
                    payloadBytes += payload;
                }
            }
            slot += step;
        }

        index = slot;
        cursor.Continuation = null;
        if (count == 0) { return 0; }
        int length = keyBytes + payloadBytes;
        var entries = cursor.Reserve(count, payloadBytes != 0, out var versions, out var deleters);
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        int start = 0;
        for (int i = 0; i < count; i++)
        {
            ref readonly var item = ref visible[i];
            int offset = item.Offset;
            ushort key = item.Key, payload = item.Payload;
            int value = offset + key;
            entries[i] = new BTreeCursor.Entry(bytes, (ushort)start, key, payload,
                BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(value, sizeof(ulong))));
            if (!versions.IsEmpty)
            {
                versions[i] = new BTreeEntryVersion(
                    new(BinaryPrimitives.ReadUInt64LittleEndian(body[(value + 8)..])),
                    item.StepBytes == 0 ? 0 :
                        BinaryPrimitives.ReadUInt32LittleEndian(body[(value + 24)..]));
                if (!deleters.IsEmpty)
                {
                    deleters[i] = new(BinaryPrimitives.ReadUInt64LittleEndian(body[(value + 16)..]));
                }
            }
            // A fixed-size copy of an integer key compiles to a single load and store.
            if (key == sizeof(ulong))
            {
                body.Slice(offset, sizeof(ulong)).CopyTo(bytes.AsSpan(start, sizeof(ulong)));
            }
            else { body.Slice(offset, key).CopyTo(bytes.AsSpan(start)); }
            start += key;
            if (payload > 0)
            {
                body.Slice(value + item.StepBytes + BTreeNode.PayloadOffset, payload)
                    .CopyTo(bytes.AsSpan(start));
                start += payload;
            }
        }
        if (lastVisible == index - step)
        {
            // The continuation always needs the full version. Its key shares the owned array.
            ref readonly var last = ref entries[^1];
            cursor.Continuation = new BTreeCursor.Position(last.Bytes, last.Offset, last.KeyLength,
                visible[count - 1].StepBytes == 0 ? 0 : node.GetStep(lastVisible), last.EntryReference, previousWriter);
        }
        return length;
    }

    private static bool IsPastEnd(ReadOnlySpan<byte> key, in IndexKeyRange range, bool reverse)
    {
        if ((reverse ? range.Start : range.End) is not { } end) { return false; }
        int comparison = key.SequenceCompareTo(end.Encoded.Span);
        return (reverse ? comparison < 0 : comparison > 0) ||
            comparison == 0 && !(reverse ? range.IsStartInclusive : range.IsEndInclusive);
    }

    private Separator CopyFence((long PageId, int Slot) fence)
    {
        using var page = _storage.PageManager.GetPage((PageId)fence.PageId);
        return Separator.FromNode(OpenNode(page.Page.AsBodySpan(), fence.PageId), fence.Slot);
    }
}
