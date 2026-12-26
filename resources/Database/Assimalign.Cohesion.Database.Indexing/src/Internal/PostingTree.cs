using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// All entry points run synchronously under the caller's structure latch. The
// dictionary publishes the returned term state in the very same physical bracket.
[DebuggerDisplay("Posting tree")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed partial class PostingTree
{
    private readonly Storage.Storage _storage;
    private readonly StoragePageLatch _latch;
    private readonly ulong _owner;
    private readonly string _name;

    internal PostingTree(Storage.Storage storage, StoragePageLatch latch, ulong ownerId, string name)
    {
        _storage = storage;
        _latch = latch;
        _owner = ownerId;
        _name = name;
    }

    internal bool SkipPostingPageLatchForTest { get; set; }
    internal Action? PageVisited { get; set; }
    internal Action<int>? BranchSearchedForTest { get; set; }
    internal Action<long, int, int, int>? BatchDecodedForTest { get; set; }

    private IndexCorruptionException Corrupt(long page, int found = Version)
    {
        IndexEventSource.Log.IndexCorruptionDetected(_storage, _name, page, found);
        return new IndexCorruptionException(_name, page, found, Version);
    }

    private Span<byte> Body(StoragePageHandle handle)
    {
        long page = (long)handle.Id;
        if (handle.Page.Type != PageType.Index || handle.Page.OwnerId != _owner) { throw Corrupt(page, 0); }
        var bytes = handle.Page.AsBodySpan();
        if (bytes.Length != PageBytes || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != PageMagic)
        { throw Corrupt(page, 0); }
        if (bytes[4] != Version) { throw Corrupt(page, bytes[4]); }
        int count = U16(bytes, 6);
        int used = U16(bytes, 8);
        if (used < PageHeader || used > bytes.Length || bytes[5] > Free ||
            bytes[5] == Leaf && count > (used - PageHeader) / 2 ||
            bytes[5] == Branch && (count == 0 || used != PageHeader + count * EdgeSize) ||
            bytes[5] == Free && (count != 0 || used != PageHeader))
        { throw Corrupt(page); }
        return bytes[..used];
    }

    private StoragePageHandle Read(long page)
    {
        PageVisited?.Invoke();
        return _storage.PageManager.GetPage((PageId)page);
    }

    private StoragePageHandle Write(StorageTransaction bracket, long page)
    {
        PageVisited?.Invoke();
        return SkipPostingPageLatchForTest ? _storage.OpenPageForWrite(bracket, (PageId)page) :
            _storage.OpenPageForWrite(bracket, (PageId)page, _latch);
    }

    private StoragePageHandle Allocate(StorageTransaction bracket, ref State state)
    {
        if (state.FreeHead == 0)
        {
            PageVisited?.Invoke();
            return SkipPostingPageLatchForTest ? _storage.AllocatePageForWrite(bracket, PageType.Index, _owner) :
                _storage.AllocatePageForWrite(bracket, PageType.Index, _latch, _owner);
        }

        long page = state.FreeHead;
        state = PopFreePage(state);
        return Write(bracket, page);
    }

    private State PopFreePage(State state)
    {
        using var pin = Read(state.FreeHead);
        var body = Body(pin);
        long next = ReadLong(body, 16);
        if (body[5] != Free || next < 0 || next == state.FreeHead) { throw Corrupt(state.FreeHead); }
        return state with { FreeHead = next };
    }

    private void Release(StorageTransaction bracket, long page, ref State state)
    {
        using var writable = Write(bracket, page);
        var body = writable.Page.AsBodySpan();
        Header(body, Free, 0, PageHeader, default);
        WriteLong(body, 16, state.FreeHead);
        body[PageHeader..].Clear();
        writable.MarkDirty();
        state = state with { FreeHead = page };
    }

    // Descend by inclusive maxima. A sibling pointer on each leaf could require
    // walking empty leaves after removals. Branch edges lead to nonempty subtrees,
    // so a predecessor miss needs at most one more descent.
    private StoragePageHandle Seek(long root, PostingPosition position, Span<Step> path, out int depth,
        out long previous, out bool hasRight)
    {
        previous = 0;
        depth = 0;
        hasRight = false;
        long page = root;
        while (depth < DepthLimit && page > 0)
        {
            var pin = Read(page);
            try
            {
                var body = Body(pin);
                if (body[5] == Leaf) { return pin; }
                if (body[5] != Branch) { throw Corrupt(page); }
                int count = U16(body, 6);
                int low = 0, high = count - 1;
                int comparisons = 0;
                while (low < high)
                {
                    comparisons++;
                    int mid = (low + high) / 2;
                    if (GetEdge(body, mid).Maximum.CompareTo(position) < 0) { low = mid + 1; }
                    else { high = mid; }
                }
                BranchSearchedForTest?.Invoke(comparisons);
                if (!path.IsEmpty) { path[depth] = new(page, low); }
                if (low > 0) { previous = GetEdge(body, low - 1).Page; }
                if (low + 1 < count) { hasRight = true; }
                page = GetEdge(body, low).Page;
            }
            catch
            {
                // On any failure before handing the leaf pin to the caller, release this page.
                pin.Dispose();
                throw;
            }
            pin.Dispose();
            depth++;
        }
        throw Corrupt(page);
    }

    internal bool TryGetLatest(PostingValue value, ulong reference, out PostingRecord record)
    {
        var state = OpenState(value);
        var bytes = value.Bytes;
        if (state.Count == 0) { record = default; return false; }
        var target = new PostingPosition(reference, ulong.MaxValue);
        if (state.Root == 0)
        {
            return FindInStream(InlineData(bytes).Span, (int)state.Count, value.PageId, target, out record);
        }
        long previous;
        using (var pin = Seek(state.Root, target, default, out _, out previous, out _))
        {
            var body = Body(pin);
            if (reference > ReadPosition(body, 16).Reference)
            {
                // A right-edge append needs no leaf decoding or predecessor visit.
                record = default;
                return false;
            }
            if (FindInStream(body[PageHeader..], U16(body, 6), (long)pin.Id, target, out record))
            { return true; }
        }
        if (previous == 0) { return false; }

        using var prior = Seek(previous, PostingPosition.Last, default, out _, out _, out _);
        var priorBody = Body(prior);
        return FindInStream(priorBody[PageHeader..], U16(priorBody, 6), (long)prior.Id, target, out record);
    }

    private bool FindInStream(ReadOnlySpan<byte> bytes, int count, long page, PostingPosition target, out PostingRecord record)
    {
        var decoder = new Decoder(this, page, bytes);
        record = default;
        bool found = false;
        for (int i = 0; i < count; i++)
        {
            var row = decoder.Read(out _, out _);
            if (row.Reference > target.Reference) { break; }
            if (row.Reference == target.Reference)
            {
                found = true;
                record = row;
            }
        }
        // Mutation arbitration only needs the identity and stamps.
        return found;
    }

    internal int? ReadDocumentLength(PostingValue value, TransactionSnapshot snapshot, ref PostingPosition position, out bool done)
    {
        var state = OpenState(value);
        if (state.Count == 0) { done = true; return null; }
        if (state.Root == 0)
        {
            return ReadLengthInStream(InlineData(value.Bytes).Span, (int)state.Count, value.PageId, snapshot, ref position, false, out done);
        }
        using var pin = Seek(state.Root, position, default, out _, out _, out bool hasRight);
        var body = Body(pin);
        return ReadLengthInStream(body[PageHeader..], U16(body, 6), (long)pin.Id, snapshot, ref position, hasRight, out done);
    }

    private int? ReadLengthInStream(ReadOnlySpan<byte> bytes, int count, long page, TransactionSnapshot snapshot,
        ref PostingPosition position, bool hasRight, out bool done)
    {
        done = true;
        ulong reference = position.Reference;
        var decoder = new Decoder(this, page, bytes);
        int examined = 0;
        for (int i = 0; i < count; i++)
        {
            var record = decoder.Read(out int offset, out int length);
            if (record.Position.CompareTo(position) < 0) { continue; }
            if (record.Reference != reference) { return null; }
            if (IsVisible(record, snapshot))
            {
                if (length != sizeof(int)) { throw Corrupt(page); }
                int documentLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
                if (documentLength < 0) { throw Corrupt(page); }
                return documentLength;
            }
            if (!record.Position.TryNext(out position) || position.Reference != reference) { return null; }
            if (++examined == BTreeCursor.ExaminationLimit)
            {
                done = i + 1 == count && !hasRight;
                return null;
            }
        }
        done = !hasRight;
        return null;
    }

    private static bool IsVisible(in PostingRecord record, TransactionSnapshot snapshot) =>
        snapshot.IsVisible(new(record.Writer)) && (record.Deleter == 0 || !snapshot.IsVisible(new(record.Deleter)));

    internal int CopyBatch(PostingValue value, TransactionSnapshot snapshot, ref PostingPosition position,
        PostingRecord[] buffer, byte[] payloadSlab, out bool done, LeafContinuation? continuation)
    {
        var state = OpenState(value);
        var bytes = value.Bytes;
        if (state.Count == 0) { done = true; return 0; }
        if (state.Root == 0)
        {
            return CopyStream(InlineData(bytes).Span, (int)state.Count, value.PageId, snapshot, ref position, buffer, payloadSlab, false, out done, null);
        }
        using var pin = Seek(state.Root, position, default, out _, out _, out bool hasRight);
        var body = Body(pin);
        return CopyStream(body[PageHeader..], U16(body, 6), (long)pin.Id, snapshot, ref position, buffer, payloadSlab, hasRight, out done, continuation);
    }

    private int CopyStream(ReadOnlySpan<byte> bytes, int count, long page, TransactionSnapshot snapshot,
        ref PostingPosition position, PostingRecord[] buffer, byte[] payloadSlab, bool hasRight, out bool done,
        LeafContinuation? continuation)
    {
        int copied = 0, examined = 0, used = 0;
        bool resume = continuation is not null && continuation.Matches(page, bytes, count, position);
        int start = resume ? continuation!.Records : 0;
        int slot = start;
        done = !hasRight;
        var decoder = resume
            ? new Decoder(this, page, bytes, continuation!.Offset, continuation.Previous)
            : new Decoder(this, page, bytes);
        while (slot < count)
        {
            var record = decoder.Read(out int offset, out int length);
            slot++;
            if (record.Position.CompareTo(position) < 0) { continue; }
            examined++;
            if (IsVisible(record, snapshot))
            {
                // A presence-only query owns no payload slab. It needs the identity and stamps alone.
                if (payloadSlab.Length != 0)
                {
                    bytes.Slice(offset, length).CopyTo(payloadSlab.AsSpan(used));
                    record = record with { Payload = payloadSlab.AsMemory(used, length) };
                    used += length;
                }
                buffer[copied++] = record;
            }
            if (!record.Position.TryNext(out position)) { done = true; break; }
            if (copied == buffer.Length || examined == BTreeCursor.ExaminationLimit)
            {
                done = slot == count && !hasRight;
                break;
            }
        }
        if (!done && slot < count)
        {
            continuation?.Remember(page, bytes, slot, decoder.Offset, decoder.Previous, resume);
        }
        BatchDecodedForTest?.Invoke(page, count, slot - start, slot - start - examined);
        return copied;
    }

    internal byte[] Insert(StorageTransaction bracket, PostingValue value, ulong reference, ulong order, ulong writer,
        ReadOnlySpan<byte> payload)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payload.Length, MaxPayloadLength);
        var row = new PostingRecord(reference, order, writer, 0, payload.ToArray());
        return Edit(bracket, value, row, Change.Insert, 0, 0, out _);
    }

    internal byte[] Erase(StorageTransaction bracket, PostingValue value, ulong reference, ulong order, ulong writer,
        out bool changed) => Edit(bracket, value, new(reference, order, writer, 0, default), Change.Erase, 0, 0, out changed);

    internal byte[] SetDeleter(StorageTransaction bracket, PostingValue value, ulong reference, ulong order, ulong writer,
        ulong expectedDeleter, ulong newDeleter, ulong deleteOrder, out bool changed) =>
        Edit(bracket, value, new PostingRecord(reference, order, writer, 0, default) { DeleteOrder = deleteOrder },
            Change.Stamp, expectedDeleter, newDeleter, out changed);

    private enum Change { Insert, Erase, Stamp }

    private byte[] Edit(StorageTransaction bracket, PostingValue value, PostingRecord row, Change change, ulong expectedDeleter,
        ulong newDeleter, out bool changed)
    {
        var state = OpenState(value);
        var bytes = value.Bytes;
        Span<Step> path = stackalloc Step[DepthLimit];
        long page = 0;
        int depth = 0;
        List<PostingRecord> records;
        if (state.Root == 0)
        {
            if (change == Change.Insert && AppendInline(value, state, row) is { } appended)
            {
                changed = true;
                return appended;
            }
            records = Decode(InlineData(bytes), (int)state.Count, value.PageId, inline: true);
        }
        else
        {
            using var pin = Seek(state.Root, row.Position, path, out depth, out _, out _);
            page = (long)pin.Id;
            var body = Body(pin);
            int count = U16(body, 6);
            var maximum = ReadPosition(body, 16);
            // A sequential build usually appends. Changing one encoded tail and its
            // directory maxima avoids materializing the other records on that leaf.
            if (change == Change.Insert && (count == 0 || row.Position.CompareTo(maximum) > 0) &&
                RecordSize(row, maximum.Reference) <= PageBytes - body.Length)
            {
                using var writable = Write(bracket, page);
                var target = writable.Page.AsBodySpan();
                int at = body.Length;
                WriteRecord(target, ref at, row, maximum.Reference);
                Header(target, Leaf, count + 1, at, row.Position);
                writable.MarkDirty();
                state = state with { Count = checked(state.Count + 1) };
                Publish(bracket, ref state, path[..depth], new(row.Position, page), default);
                changed = true;
                return NewState(state, 32);
            }
            records = Decode(body[PageHeader..].ToArray(), count, page, inline: false);
        }

        int index = 0;
        while (index < records.Count && records[index].Position.CompareTo(row.Position) < 0) { index++; }
        bool matches = index < records.Count && records[index].Position == row.Position;
        if (change == Change.Insert)
        {
            if (matches) { throw new IndexException(ErrorMessages.PostingConflict); }
            records.Insert(index, row);
            state = state with { Count = checked(state.Count + 1) };
        }
        else
        {
            if (!matches || records[index].Writer != row.Writer ||
                change == Change.Stamp && (records[index].Deleter != expectedDeleter ||
                    expectedDeleter != 0 && records[index].DeleteOrder != row.DeleteOrder))
            { changed = false; return bytes; }

            if (change == Change.Erase)
            {
                records.RemoveAt(index);
                state = RaiseUndoFloor(state with { Count = state.Count - 1 }, row.Order, row.Writer);
            }
            else
            {
                records[index] = records[index] with { Deleter = newDeleter, DeleteOrder = newDeleter == 0 ? 0 : row.DeleteOrder };
                if (newDeleter == 0) { state = RaiseUndoFloor(state, row.DeleteOrder, expectedDeleter); }
            }
        }

        changed = true;
        return Store(bracket, state, bytes.Length, page, path[..depth], records);
    }

    // A new document usually comes last in the list of each of its words. Its record then goes behind
    // the encoded ones, which are read once and not materialized. Null when the row belongs elsewhere.
    private byte[]? AppendInline(PostingValue value, State state, in PostingRecord row)
    {
        var stream = InlineData(value.Bytes).Span;
        var decoder = new Decoder(this, value.PageId, stream);
        for (long i = 0; i < state.Count; i++) { decoder.Read(out _, out _); }
        if (row.Position.CompareTo(decoder.Previous) <= 0) { return null; }
        if (decoder.HasDataLeft) { throw Corrupt(value.PageId); }
        int at = StateHeader + decoder.Offset;
        int size = at + RecordSize(row, decoder.Previous.Reference);
        if (size + FloorSize(state) > InlineLimit) { return null; }
        byte[] inline = NewInline(state with { Count = state.Count + 1 }, size, value.Bytes.Length);
        stream[..decoder.Offset].CopyTo(inline.AsSpan(StateHeader));
        WriteRecord(inline, ref at, row, decoder.Previous.Reference);
        return inline;
    }

    private static State RaiseUndoFloor(State state, ulong order, ulong writer) => state with
    {
        UndoFloor = Math.Max(state.UndoFloor, checked(order + 1)),
        UndoWriter = Math.Max(state.UndoWriter, writer)
    };

    internal byte[] MaintainPage(Func<StorageTransaction> claimWrite, PostingValue value, ref PostingPosition position, ulong bound,
        IReadOnlySet<TransactionSequence>? aborted, bool isDocuments, out long removed, out long restored,
        out long removedLength, out bool done, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var state = OpenState(value);
        var bytes = value.Bytes;
        removed = 0;
        restored = 0;
        removedLength = 0;
        if (state.Count == 0) { done = true; return bytes; }

        Span<Step> path = stackalloc Step[DepthLimit];
        long page = 0;
        int depth = 0;
        bool hasRight = false;
        List<PostingRecord> records;
        if (state.Root == 0) { records = Decode(InlineData(bytes), (int)state.Count, value.PageId, inline: true); }
        else
        {
            using var pin = Seek(state.Root, position, path, out depth, out _, out hasRight);
            var body = Body(pin);
            page = (long)pin.Id;
            records = Decode(body[PageHeader..].ToArray(), U16(body, 6), page, inline: false);
        }
        var last = records.Count == 0 ? default : records[^1].Position;
        bool changed = false;
        int survivors = 0;
        for (int index = 0; index < records.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var record = records[index];
            bool remove = aborted is null ? record.Deleter != 0 && record.Deleter < bound :
                record.Writer != 0 && aborted.Contains(new(record.Writer));
            if (remove)
            {
                if (isDocuments)
                {
                    if (record.Payload.Length != sizeof(int)) { throw Corrupt(page == 0 ? value.PageId : page); }
                    removedLength += BinaryPrimitives.ReadInt32LittleEndian(record.Payload.Span);
                }
                removed++;
                changed = true;
                continue;
            }
            if (aborted is not null && record.Deleter != 0 && aborted.Contains(new(record.Deleter)))
            { record = record with { Deleter = 0, DeleteOrder = 0 }; restored++; changed = true; }
            if (aborted is null && record.Deleter == 0 && record.Writer != 0 && record.Writer < bound)
            { record = record with { Writer = 0 }; changed = true; }
            records[survivors++] = record;
        }
        records.RemoveRange(survivors, records.Count - survivors);
        done = !hasRight || !last.TryNext(out position);
        if (!changed) { return bytes; }
        token.ThrowIfCancellationRequested();
        return Store(claimWrite(), state with { Count = state.Count - removed }, bytes.Length, page, path[..depth], records);
    }

    // Runs after maintenance reached the end of a term. No writer below the bound holds a
    // receipt, so its undo floor can go. A term without postings then returns its pages:
    // the free chain in bounded steps, and at last the root. Null tells the dictionary to
    // remove the entry in the same bracket. Readers never open a page of an empty term.
    internal byte[]? Settle(Func<StorageTransaction> claimWrite, PostingValue value, ulong bound, out bool done)
    {
        done = true;
        var state = OpenState(value);
        if (state.UndoWriter >= bound) { return value.Bytes; }
        if (state.Count != 0)
        {
            if (state.UndoFloor == 0) { return value.Bytes; }
            claimWrite();
            var kept = value.Bytes[..^UndoFloorBytes];
            kept[6] = 0;
            return kept;
        }

        var bracket = claimWrite();
        for (int released = 0; state.FreeHead != 0; released++)
        {
            if (released == ReleaseLimit)
            {
                done = false;
                return NewState(state with { UndoFloor = 0, UndoWriter = 0 }, 32);
            }
            long page = state.FreeHead;
            state = PopFreePage(state);
            _storage.FreePage(bracket, (PageId)page, _latch);
        }
        if (state.Root != 0) { _storage.FreePage(bracket, (PageId)state.Root, _latch); }
        return null;
    }

    private sealed class DebugView
    {
        public DebugView(PostingTree tree) { _ = tree; }
    }
}
