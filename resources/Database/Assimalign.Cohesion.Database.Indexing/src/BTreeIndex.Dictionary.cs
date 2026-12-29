using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing;

public sealed partial class BTreeIndex
{
    // Physical posting dictionaries have exactly one writer-zero mapping per key.
    // The caller already owns the shared structure latch for the entire operation.
    internal PostingValue ReadDictionaryValue(IndexKey key, StorageTransaction? bracket = null)
    {
        var position = BTreeSearchKey.AtEntry(key.Encoded.Span, 0, 0, 0);
        long id = Descend(position, null);
        using var page = bracket is null ? _storage.PageManager.GetPage((PageId)id) : _storage.OpenPageForWrite(bracket, (PageId)id, _latch);
        var leaf = OpenNode(page.Page.AsBodySpan(), id);
        int slot = leaf.FindLowerBound(position);
        return new PostingValue(id, slot < leaf.EntryCount && leaf.CompareToEntry(position, slot) == 0
            ? leaf.GetPayload(slot).ToArray() : null);
    }

    internal void ClaimDictionaryLeaf(StorageTransaction bracket, IndexKey key)
    {
        long id = Descend(BTreeSearchKey.AtEntry(key.Encoded.Span, 0, 0, 0), null);
        using var page = _storage.OpenPageForWrite(bracket, (PageId)id, _latch);
    }

    internal void WriteDictionaryValue(StorageTransaction bracket, IndexKey key, PostingValue previous, byte[] value)
    {
        if (previous.Bytes.AsSpan().SequenceEqual(value)) { return; }
        if (previous.Data is null)
        {
            InsertCore(bracket, key.Encoded.Span, 0, 0, 0, 0, value);
            return;
        }
        ReplacePhysicalPayload(bracket, key, 0, value, default);
    }

    internal void RemoveDictionaryValue(StorageTransaction bracket, IndexKey key)
    {
        var position = BTreeSearchKey.AtEntry(key.Encoded.Span, 0, 0, 0);
        var path = new List<PathEntry>();
        long id = Descend(position, path);
        long previous, next;
        bool empty;
        using (var page = _storage.OpenPageForWrite(bracket, (PageId)id, _latch))
        {
            var leaf = OpenNode(page.Page.AsBodySpan(), id);
            int slot = leaf.FindLowerBound(position);
            if (slot == leaf.EntryCount || leaf.CompareToEntry(position, slot) != 0) { return; }
            leaf.RemoveLeafEntry(slot);
            page.MarkDirty();
            (previous, next, empty) = (leaf.PrevLeaf, leaf.NextLeaf, leaf.EntryCount == 0);
        }

        // The last leaf of the tree stays, as it does when a prune empties it.
        int depth = empty ? FindBranch(path) : -1;
        if (depth >= 0) { UnlinkLeaf(bracket, path, depth, id, previous, next); }
    }

    internal bool TryGetDictionaryKey(IndexKey start, bool inclusive, out IndexKey key)
    {
        var position = inclusive ? BTreeSearchKey.AtKey(start.Encoded.Span) : BTreeSearchKey.AfterKey(start.Encoded.Span);
        long id = Descend(position, null);
        bool first = true;
        while (id >= 0)
        {
            using var page = _storage.PageManager.GetPage((PageId)id);
            var leaf = OpenNode(page.Page.AsBodySpan(), id);
            int slot = first ? leaf.FindLowerBound(position) : 0;
            if (slot < leaf.EntryCount)
            {
                key = new IndexKey(leaf.GetKey(slot).ToArray());
                return true;
            }
            first = false;
            id = leaf.NextLeaf;
        }
        key = default;
        return false;
    }
}
