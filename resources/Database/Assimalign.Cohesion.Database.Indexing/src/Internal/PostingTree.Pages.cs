using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class PostingTree
{
    private byte[] Store(StorageTransaction bracket, State state, long page, ReadOnlySpan<Step> path, List<PostingRecord> records)
    {
        int size = StreamSize(records, 0, records.Count);
        int floorSize = state.UndoFloor == 0 ? 0 : UndoFloorBytes;
        if (state.Root == 0 && StateHeader + size + floorSize <= InlineLimit)
        {
            byte[] inline = NewState(state, StateHeader + size);
            WriteStream(inline, StateHeader, records, 0, records.Count);
            return inline;
        }

        if (records.Count == 0 && !path.IsEmpty)
        {
            ClaimPath(bracket, path, page);
            Publish(bracket, ref state, path, default, default, retiredLeaf: page);
        }
        else if (size <= PageBytes - PageHeader)
        {
            var edge = WriteLeaf(bracket, ref state, page, records, 0, records.Count);
            Publish(bracket, ref state, path, edge, default);
        }
        else
        {
            ClaimPath(bracket, path, page);
            // The largest record fits either half of a page. Divide by encoded
            // bytes, accounting for a complete first reference on the new leaf.
            int at = 0, split = 0;
            ulong previous = 0;
            do
            {
                var record = records[split++];
                at += RecordSize(record, previous);
                previous = record.Reference;
            }
            while (at < size / 2);
            var upper = WriteLeaf(bracket, ref state, 0, records, split, records.Count);
            var lower = WriteLeaf(bracket, ref state, path.IsEmpty ? 0 : page, records, 0, split);
            IndexEventSource.Log.PageSplit(_storage, _name, lower.Page, true, records.Count);
            Publish(bracket, ref state, path, lower, upper);
        }
        return NewState(state, 32);
    }

    private void ClaimPath(StorageTransaction bracket, ReadOnlySpan<Step> path, long page)
    {
        // A conflicting raw bracket must fail before a split narrows the old
        // leaf, or an unlink changes its first ancestor. Handles need no dirty
        // mark: Storage holds each write reservation for the bracket lifetime.
        if (page != 0) { using var leaf = Write(bracket, page); }
        foreach (var step in path) { using var parent = Write(bracket, step.Page); }
    }

    private Edge WriteLeaf(StorageTransaction bracket, ref State state, long page, List<PostingRecord> records, int start, int end)
    {
        using var writable = page == 0 ? Allocate(bracket, ref state) : Write(bracket, page);
        var body = writable.Page.AsBodySpan();
        var maximum = end > start ? records[end - 1].Position : default;
        int used = WriteStream(body, PageHeader, records, start, end);
        Header(body, Leaf, end - start, used, maximum);
        body[used..].Clear();
        writable.MarkDirty();
        return new(maximum, (long)writable.Id);
    }

    private Edge WriteBranch(StorageTransaction bracket, ref State state, long page, ReadOnlySpan<Edge> edges)
    {
        using var writable = page == 0 ? Allocate(bracket, ref state) : Write(bracket, page);
        var body = writable.Page.AsBodySpan();
        Header(body, Branch, edges.Length, PageHeader + edges.Length * EdgeSize, edges[^1].Maximum);
        int offset = PageHeader;
        foreach (var edge in edges)
        {
            WritePosition(body, offset, edge.Maximum);
            WriteLong(body, offset + 16, edge.Page);
            offset += EdgeSize;
        }
        body[offset..].Clear();
        writable.MarkDirty();
        return new(edges[^1].Maximum, (long)writable.Id);
    }

    // Publish the changed inclusive maxima bottom-up. A deletion that empties a
    // subtree unlinks its edge and retains its page on the term's reusable chain.
    // A nonempty underfull page needs no redistribution. The top pointer is in
    // the physical term state and changes in the same latched bracket.
    private void Publish(StorageTransaction bracket, ref State state, ReadOnlySpan<Step> path, Edge lower, Edge upper, long retiredLeaf = 0)
    {
        Span<Edge> scratch = stackalloc Edge[EdgeCapacity + 1];
        Span<long> retired = stackalloc long[DepthLimit + 1];
        int retiredCount = 0;
        if (retiredLeaf != 0) { retired[retiredCount++] = retiredLeaf; }
        bool rootChanged = true;
        for (int i = path.Length - 1; i >= 0; i--)
        {
            var step = path[i];
            int newCount;
            using (var pin = Read(step.Page))
            {
                var body = Body(pin);
                int count = U16(body, 6);
                if (body[5] != Branch || step.Slot >= count) { throw Corrupt(step.Page); }
                if (upper.Page == 0 && lower == GetEdge(body, step.Slot)) { rootChanged = false; break; }
                // The common insert changes only one maximum. Do not copy or
                // re-encode the remaining (up to several hundred) branch edges.
                if (lower.Page != 0 && upper.Page == 0)
                {
                    using var writable = Write(bracket, step.Page);
                    var target = writable.Page.AsBodySpan();
                    int offset = PageHeader + step.Slot * EdgeSize;
                    WritePosition(target, offset, lower.Maximum);
                    WriteLong(target, offset + 16, lower.Page);
                    if (step.Slot == count - 1) { WritePosition(target, 16, lower.Maximum); }
                    writable.MarkDirty();
                    if (step.Slot != count - 1) { rootChanged = false; break; }
                    lower = new(lower.Maximum, step.Page);
                    continue;
                }
                newCount = 0;
                for (int n = 0; n < count; n++)
                {
                    if (n != step.Slot) { scratch[newCount++] = GetEdge(body, n); continue; }
                    if (lower.Page != 0) { scratch[newCount++] = lower; }
                    if (upper.Page != 0) { scratch[newCount++] = upper; }
                }
            }

            upper = default;
            if (newCount == 0)
            {
                if (i > 0) { retired[retiredCount++] = step.Page; }
                lower = default;
            }
            else if (newCount == 1 && i == 0)
            {
                // Copy the surviving node over the stable root. Claim both before
                // publishing its body. The old child joins the free chain last.
                var survivor = scratch[0];
                using var source = Write(bracket, survivor.Page);
                using var root = Write(bracket, step.Page);
                var sourceBody = Body(source);
                var rootBody = root.Page.AsBodySpan();
                sourceBody.CopyTo(rootBody);
                rootBody[sourceBody.Length..].Clear();
                root.MarkDirty();
                retired[retiredCount++] = survivor.Page;
                lower = new(survivor.Maximum, step.Page);
            }
            else if (newCount <= EdgeCapacity)
            {
                lower = WriteBranch(bracket, ref state, step.Page, scratch[..newCount]);
            }
            else
            {
                int split = newCount / 2;
                upper = WriteBranch(bracket, ref state, 0, scratch[split..newCount]);
                lower = WriteBranch(bracket, ref state, i == 0 ? 0 : step.Page, scratch[..split]);
                IndexEventSource.Log.PageSplit(_storage, _name, lower.Page, false, newCount);
            }
        }

        if (rootChanged && upper.Page != 0)
        {
            scratch[0] = lower;
            scratch[1] = upper;
            lower = WriteBranch(bracket, ref state, state.Root, scratch[..2]);
            IndexEventSource.Log.RootGrown(_storage, _name, lower.Page);
        }
        else if (rootChanged && lower.Page == 0)
        {
            using var empty = Write(bracket, state.Root);
            var body = empty.Page.AsBodySpan();
            Header(body, Leaf, 0, PageHeader, default);
            body[PageHeader..].Clear();
            empty.MarkDirty();
            lower = new(default, (long)empty.Id);
        }
        if (rootChanged) { state = state with { Root = lower.Page }; }
        // Every reachable edge now addresses a complete node, including the
        // root that the dictionary still names. A late failure can leave private
        // free-list bookkeeping incomplete only until the caller rolls back.
        for (int i = 0; i < retiredCount; i++) { Release(bracket, retired[i], ref state); }
    }
}
