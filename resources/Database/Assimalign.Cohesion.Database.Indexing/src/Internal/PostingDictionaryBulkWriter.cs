using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Each level retains only its rightmost unfinished node. All earlier nodes
// are detached owner pages until Finish installs the root in the final bracket.
[DebuggerDisplay("Sorted posting dictionary writer")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class PostingDictionaryBulkWriter
{
    private readonly Storage.Storage _storage;
    private readonly StoragePageLatch _latch;
    private readonly ulong _owner;
    private readonly byte[] _leaf = new byte[Page.Size - Page.HeaderSize];
    private readonly List<(byte[] Body, IndexKey LowerBound)> _branches = [];
    private readonly int _reservedBytes;
    private IndexKey _leafLowerBound;
    private long _previousLeaf = -1;

    internal PostingDictionaryBulkWriter(Storage.Storage storage, StoragePageLatch latch, ulong owner)
    {
        _storage = storage;
        _latch = latch;
        _owner = owner;
        var leaf = BTreeNode.Initialize(_leaf, BTreeNode.LeafKind);
        int capacity = leaf.FreeSpace + BTreeNode.DirectorySlotSize;
        _reservedBytes = capacity - capacity * PostingIndex.BulkFillPercent / 100;
    }

    internal void Append(StorageTransaction bracket, IndexKey key, byte[] value)
    {
        var leaf = new BTreeNode(_leaf);
        if (leaf.FreeSpace - BTreeNode.LeafEntrySize(key.Length, value.Length) < _reservedBytes)
        {
            // The first distinguishing byte is a strict upper bound for the
            // preceding leaf and a lower bound for the next one's first key.
            int prefix = leaf.GetKey(leaf.EntryCount - 1).CommonPrefixLength(key.Encoded.Span) + 1;
            FlushLeaf(bracket);
            _leafLowerBound = new IndexKey(key.Encoded[..prefix].ToArray());
            leaf = BTreeNode.Initialize(_leaf, BTreeNode.LeafKind);
        }
        leaf.InsertLeafEntry(leaf.EntryCount, key.Encoded.Span, 0, 0, 0, value);
    }

    internal void Finish(StorageTransaction bracket, long existingRootPageId)
    {
        byte[] root = _leaf;
        if (_branches.Count != 0)
        {
            FlushLeaf(bracket);
            for (int level = 0; level < _branches.Count - 1; level++)
            {
                FlushBranch(bracket, level);
            }
            root = _branches[^1].Body;
        }
        using var page = _storage.OpenPageForWrite(bracket, (PageId)existingRootPageId, _latch);
        root.AsSpan().CopyTo(page.Page.AsBodySpan());
        page.MarkDirty();
    }

    private void FlushLeaf(StorageTransaction bracket)
    {
        var leaf = new BTreeNode(_leaf);
        leaf.PrevLeaf = _previousLeaf;
        long id = AllocateNode(bracket, _leaf);
        if (_previousLeaf >= 0)
        {
            using var prior = _storage.OpenPageForWrite(bracket, (PageId)_previousLeaf, _latch);
            var previous = new BTreeNode(prior.Page.AsBodySpan());
            previous.NextLeaf = id;
            prior.MarkDirty();
        }
        _previousLeaf = id;
        AppendChild(bracket, 0, _leafLowerBound, id);
    }

    private void AppendChild(StorageTransaction bracket, int level, IndexKey lowerBound, long child)
    {
        byte[] body;
        if (level == _branches.Count)
        {
            body = new byte[_leaf.Length];
            _branches.Add((body, lowerBound));
        }
        else
        {
            body = _branches[level].Body;
            var branch = new BTreeNode(body);
            if (branch.FreeSpace - BTreeNode.InternalEntrySize(lowerBound.Length, BTreeTiebreaker.None) >= _reservedBytes)
            {
                branch.InsertInternalEntry(branch.EntryCount, BTreeSearchKey.AtKey(lowerBound.Encoded.Span), child);
                return;
            }
            FlushBranch(bracket, level);
            _branches[level] = (body, lowerBound);
        }

        var next = BTreeNode.Initialize(body, BTreeNode.InternalKind);
        next.LeftmostChild = child;
    }

    private void FlushBranch(StorageTransaction bracket, int level)
    {
        var (body, lowerBound) = _branches[level];
        long id = AllocateNode(bracket, body);
        AppendChild(bracket, level + 1, lowerBound, id);
    }

    private long AllocateNode(StorageTransaction bracket, byte[] body)
    {
        using var page = _storage.AllocatePageForWrite(bracket, PageType.Index, _latch, _owner);
        body.AsSpan().CopyTo(page.Page.AsBodySpan());
        page.MarkDirty();
        return (long)page.Id;
    }

    private sealed class DebugView
    {
        public DebugView(PostingDictionaryBulkWriter value) { _ = value; }
    }
}
