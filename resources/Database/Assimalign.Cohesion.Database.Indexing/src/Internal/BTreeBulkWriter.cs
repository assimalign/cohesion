using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

using Separator = Assimalign.Cohesion.Database.Indexing.Internal.BTreeEntryOrder.Separator;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

/// <summary>
/// Builds a B+tree from entries in ascending order, from the leaves up.
/// </summary>
/// <remarks>
/// An append fills a leaf in memory and needs neither a bracket nor the latch. Each level
/// keeps its rightmost unfinished node in memory. The pages it writes belong to the owner, but
/// nothing reaches them until <see cref="Finish"/> puts the root's contents into the tree's root page.
/// </remarks>
[DebuggerDisplay("Sorted B+tree writer, {FullLeaves} full leaves")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class BTreeBulkWriter
{
    private readonly Storage.Storage _storage;
    private readonly StoragePageLatch _latch;
    private readonly ulong _owner;
    private readonly List<(byte[] Body, Separator? LowerBound)> _full = [];
    private readonly Stack<byte[]> _spare = [];
    private readonly List<(byte[] Body, Separator? LowerBound)> _branches = [];
    private readonly int _reservedBytes;
    private byte[] _leaf = new byte[Page.Size - Page.HeaderSize];
    private Separator? _leafLowerBound;
    private long _previousLeaf = -1;

    internal BTreeBulkWriter(Storage.Storage storage, StoragePageLatch latch, ulong owner)
    {
        _storage = storage;
        _latch = latch;
        _owner = owner;
        var leaf = BTreeNode.Initialize(_leaf, BTreeNode.LeafKind);
        int capacity = leaf.FreeSpace + BTreeNode.DirectorySlotSize;
        _reservedBytes = capacity - capacity * PostingIndex.BulkFillPercent / 100;
    }

    /// <summary>
    /// Gets the number of full leaves that have no page yet.
    /// </summary>
    internal int FullLeaves => _full.Count;

    /// <summary>
    /// Appends a live or ended version. Returns false if the input is out of order.
    /// </summary>
    internal bool TryAppend(ReadOnlySpan<byte> key, ulong entryReference, ulong writer, uint step,
        ReadOnlySpan<byte> payload = default, ulong deleter = 0)
    {
        var leaf = new BTreeNode(_leaf);
        int count = leaf.EntryCount;
        if (count != 0)
        {
            var position = BTreeSearchKey.AtEntry(key, entryReference, writer, step);
            if (leaf.CompareToEntry(position, count - 1) <= 0) { return false; }
            if (leaf.FreeSpace - BTreeNode.LeafEntrySize(key.Length, step, payload.Length) < _reservedBytes)
            {
                var separator = BTreeEntryOrder.BuildSeparator(leaf.GetLeafEntry(count - 1).Position, position);
                _full.Add((_leaf, _leafLowerBound));
                _leaf = _spare.TryPop(out byte[]? spare) ? spare : new byte[_leaf.Length];
                _leafLowerBound = separator;
                leaf = BTreeNode.Initialize(_leaf, BTreeNode.LeafKind);
                count = 0;
            }
        }
        leaf.InsertLeafEntry(count, key, entryReference, writer, step, deleter, payload);
        return true;
    }

    /// <summary>
    /// Gives every full leaf its page. The caller holds the latch exclusively.
    /// </summary>
    internal void Write(StorageTransaction bracket)
    {
        foreach (var (body, lowerBound) in _full)
        {
            WriteLeaf(bracket, body, lowerBound);
            _spare.Push(body);
        }
        _full.Clear();
    }

    /// <summary>
    /// Writes what is left and installs the root's contents. The caller holds the latch exclusively.
    /// </summary>
    internal void Finish(StorageTransaction bracket, long rootPageId)
    {
        Write(bracket);
        byte[] root = _leaf;
        if (_branches.Count != 0)
        {
            WriteLeaf(bracket, _leaf, _leafLowerBound);
            for (int level = 0; level < _branches.Count - 1; level++)
            {
                WriteBranch(bracket, level);
            }
            root = _branches[^1].Body;
        }
        using var page = _storage.OpenPageForWrite(bracket, (PageId)rootPageId, _latch);
        root.AsSpan().CopyTo(page.Page.AsBodySpan());
        page.MarkDirty();
    }

    private void WriteLeaf(StorageTransaction bracket, byte[] body, Separator? lowerBound)
    {
        var leaf = new BTreeNode(body);
        leaf.PrevLeaf = _previousLeaf;
        long id = AllocateNode(bracket, body);
        if (_previousLeaf >= 0)
        {
            using var prior = _storage.OpenPageForWrite(bracket, (PageId)_previousLeaf, _latch);
            var previous = new BTreeNode(prior.Page.AsBodySpan());
            previous.NextLeaf = id;
            prior.MarkDirty();
        }
        _previousLeaf = id;
        AppendChild(bracket, 0, lowerBound, id);
    }

    // Only the first child of a level has no lower bound, and it needs no separator.
    private void AppendChild(StorageTransaction bracket, int level, Separator? lowerBound, long child)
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
            if (branch.FreeSpace - BTreeNode.InternalEntrySize(lowerBound!.Key.Length, lowerBound.Tiebreaker) >= _reservedBytes)
            {
                branch.InsertInternalEntry(branch.EntryCount, lowerBound.AsSearchKey(), child);
                return;
            }
            WriteBranch(bracket, level);
            _branches[level] = (body, lowerBound);
        }

        var next = BTreeNode.Initialize(body, BTreeNode.InternalKind);
        next.LeftmostChild = child;
    }

    private void WriteBranch(StorageTransaction bracket, int level)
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
        private readonly BTreeBulkWriter _target;

        public DebugView(BTreeBulkWriter value)
        {
            _target = value;
        }

        public int FullLeaves => _target.FullLeaves;
        public int Levels => _target._branches.Count;
    }
}
