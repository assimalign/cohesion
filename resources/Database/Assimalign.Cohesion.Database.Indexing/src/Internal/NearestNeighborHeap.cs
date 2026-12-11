using System;
using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// A max-heap. The root is the first entry to evict, including at a tied cutoff.
[DebuggerDisplay("NearestNeighborHeap")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class NearestNeighborHeap
{
    private readonly int _limit;
    private (ulong EntryReference, double Distance)[] _items = [];
    private int _count;

    internal NearestNeighborHeap(int limit)
    {
        _limit = limit;
    }

    internal void Consider((ulong EntryReference, double Distance) candidate)
    {
        if (_count == _limit)
        {
            if (Compare(candidate, _items[0]) < 0)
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
            if (Compare(_items[parent], candidate) >= 0)
            {
                break;
            }
            _items[child] = _items[parent];
            child = parent;
        }
        _items[child] = candidate;
    }

    internal ReadOnlyMemory<(ulong EntryReference, double Distance)> Finish()
    {
        for (int end = _count - 1; end > 0; end--)
        {
            var last = _items[end];
            _items[end] = _items[0];
            SiftDown(last, end);
        }
        return _items.AsMemory(0, _count);
    }

    private void SiftDown((ulong EntryReference, double Distance) item, int length)
    {
        int parent = 0;
        while (parent < length / 2)
        {
            int child = 2 * parent + 1;
            if (child + 1 < length && Compare(_items[child], _items[child + 1]) < 0)
            {
                child++;
            }
            if (Compare(item, _items[child]) >= 0)
            {
                break;
            }
            _items[parent] = _items[child];
            parent = child;
        }
        _items[parent] = item;
    }

    private static int Compare((ulong EntryReference, double Distance) left, (ulong EntryReference, double Distance) right)
    {
        int byDistance = left.Distance.CompareTo(right.Distance);
        return byDistance == 0 ? left.EntryReference.CompareTo(right.EntryReference) : byDistance;
    }

    private sealed class DebugView
    {
        public DebugView(NearestNeighborHeap value) { }
    }
}
