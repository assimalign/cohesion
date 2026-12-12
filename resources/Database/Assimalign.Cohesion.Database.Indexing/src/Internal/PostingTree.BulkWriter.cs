using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal sealed partial class PostingTree
{
    // The caller has verified the order and owns the unopened index. Each completed
    // page belongs to its owner immediately, even before a directory edge reaches it.
    [DebuggerDisplay("Sorted posting writer")]
    [DebuggerTypeProxy(typeof(DebugView))]
    internal sealed class BulkWriter
    {
        private const int LeafTarget = (PageBytes - PageHeader) * PostingIndex.BulkFillPercent / 100;
        private const int BranchTarget = EdgeCapacity * PostingIndex.BulkFillPercent / 100;

        private readonly PostingTree _tree;
        private readonly List<List<Edge>> _levels = [];
        private byte[] _slab = new byte[InlineLimit - StateHeader];
        private State _state;
        private int _used;
        private int _leafCount;
        private PostingPosition _maximum;

        internal BulkWriter(PostingTree tree)
        {
            _tree = tree;
        }

        internal void Append(StorageTransaction bracket, in PostingRecord record)
        {
            int size = RecordSize(record, _maximum.Reference);
            if (_used + size > LeafTarget)
            {
                AddEdge(bracket, 0, FlushLeaf(bracket));
                size = RecordSize(record, 0);
            }
            if (_used + size > _slab.Length)
            {
                Array.Resize(ref _slab, LeafTarget);
            }
            WriteRecord(_slab, ref _used, record, _maximum.Reference);
            _maximum = record.Position;
            _leafCount++;
            _state = _state with { Count = checked(_state.Count + 1) };
        }

        internal byte[] Finish(StorageTransaction bracket)
        {
            byte[] value;
            if (_levels.Count == 0 && StateHeader + _used <= InlineLimit)
            {
                value = NewState(_state, StateHeader + _used);
                _slab.AsSpan(0, _used).CopyTo(value.AsSpan(StateHeader));
            }
            else
            {
                // Fold the remaining right edge bottom-up. Only the root may elide a
                // one-child level: siblings must address subtrees of the same height.
                var root = FlushLeaf(bracket);
                for (int level = 0; level < _levels.Count; level++)
                {
                    AddEdge(bracket, level, root);
                    root = FlushBranch(bracket, level);
                }
                value = NewState(_state with { Root = root.Page }, 32);
            }

            _levels.Clear();
            _state = default;
            _maximum = default;
            _used = 0;
            _leafCount = 0;
            return value;
        }

        private Edge FlushLeaf(StorageTransaction bracket)
        {
            using var page = _tree.Allocate(bracket, ref _state);
            var body = page.Page.AsBodySpan();
            int end = PageHeader + _used;
            Header(body, Leaf, _leafCount, end, _maximum);
            _slab.AsSpan(0, _used).CopyTo(body[PageHeader..]);
            body[end..].Clear();
            page.MarkDirty();
            var edge = new Edge(_maximum, (long)page.Id);
            _maximum = default;
            _used = 0;
            _leafCount = 0;
            return edge;
        }

        private Edge FlushBranch(StorageTransaction bracket, int level)
        {
            var edges = _levels[level];
            var parent = _tree.WriteBranch(bracket, ref _state, 0, CollectionsMarshal.AsSpan(edges));
            edges.Clear();
            return parent;
        }

        private void AddEdge(StorageTransaction bracket, int level, Edge edge)
        {
            if (level == _levels.Count) { _levels.Add([]); }
            if (_levels[level].Count == BranchTarget)
            {
                AddEdge(bracket, level + 1, FlushBranch(bracket, level));
            }
            _levels[level].Add(edge);
        }

        private sealed class DebugView
        {
            public DebugView(BulkWriter value) { _ = value; }
        }
    }
}
