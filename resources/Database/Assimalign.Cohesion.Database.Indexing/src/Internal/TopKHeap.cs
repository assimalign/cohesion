using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// The comparer puts the best match first. The max-heap keeps the first match to evict at its root.
[DebuggerDisplay("TopKHeap")]
[DebuggerTypeProxy(typeof(TopKHeap<,>.DebugView))]
internal sealed class TopKHeap<TMatch, TComparer>
    where TMatch : unmanaged
    where TComparer : struct, IComparer<TMatch>
{
    private static readonly TComparer _order = new();
    private readonly int _limit;
    private TMatch[] _items = [];
    private int _count;

    internal TopKHeap(int limit)
    {
        _limit = limit;
    }

    internal void Consider(TMatch candidate)
    {
        if (_count == _limit)
        {
            if (_order.Compare(candidate, _items[0]) < 0)
            {
                SiftDown(candidate, _count);
            }
            return;
        }

        if (_count == _items.Length)
        {
            int capacity = _count == 0 ? Math.Min(4, _limit) : _count + Math.Min(_count, _limit - _count);
            Array.Resize(ref _items, capacity);
        }
        int child = _count++;
        while (child > 0)
        {
            int parent = (child - 1) / 2;
            if (_order.Compare(_items[parent], candidate) >= 0)
            {
                break;
            }
            _items[child] = _items[parent];
            child = parent;
        }
        _items[child] = candidate;
    }

    internal ReadOnlyMemory<TMatch> Finish()
    {
        Sort();
        return _items.AsMemory(0, _count);
    }

    internal TMatch[] FinishArray()
    {
        Sort();
        if (_count != _items.Length) { Array.Resize(ref _items, _count); }
        return _items;
    }

    private void Sort()
    {
        for (int end = _count - 1; end > 0; end--)
        {
            var last = _items[end];
            _items[end] = _items[0];
            SiftDown(last, end);
        }
    }

    private void SiftDown(TMatch item, int length)
    {
        int parent = 0;
        while (parent < length / 2)
        {
            int child = 2 * parent + 1;
            if (child + 1 < length && _order.Compare(_items[child], _items[child + 1]) < 0)
            {
                child++;
            }
            if (_order.Compare(item, _items[child]) >= 0)
            {
                break;
            }
            _items[parent] = _items[child];
            parent = child;
        }
        _items[parent] = item;
    }

    private sealed class DebugView
    {
        public DebugView(TopKHeap<TMatch, TComparer> value) { }
    }
}

internal readonly struct VectorMatchComparer : IComparer<VectorMatch>
{
    public int Compare(VectorMatch left, VectorMatch right)
    {
        int byDistance = left.Distance.CompareTo(right.Distance);
        return byDistance == 0 ? left.EntryReference.CompareTo(right.EntryReference) : byDistance;
    }
}

internal readonly struct PostingMatchComparer : IComparer<PostingMatch>
{
    public int Compare(PostingMatch left, PostingMatch right)
    {
        int byRank = right.Rank.CompareTo(left.Rank);
        return byRank == 0 ? left.EntryReference.CompareTo(right.EntryReference) : byRank;
    }
}
