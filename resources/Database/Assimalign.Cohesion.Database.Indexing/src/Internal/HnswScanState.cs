using System;
using System.Diagnostics;
using System.Threading;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

// Each heap holds indices into the same bounded array. The frontier retains both
// ordinary beam candidates and overflow; the output heap retains visible ranks.
// The scan threads no page handles or vector copies through either queue.
[DebuggerDisplay("HnswScanState")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class HnswScanState
{
    [DebuggerDisplay("Candidate")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private struct Candidate
    {
        internal uint Address;
        internal bool Invalidated;
        internal bool Visible;
        internal bool Pending;
        internal bool Expanded;
        internal ulong Reference;
        internal ulong Writer;
        internal double Distance;

        private sealed class DebugView
        {
            public DebugView(Candidate value) { }
        }
    }

    private readonly HnswPages _pages;
    private readonly DatabaseVector _query;
    private readonly TransactionSnapshot _snapshot;
    private readonly double _norm;
    private readonly int _maxVisits;
    private readonly int _ef;
    private readonly Candidate[] _rows;
    private readonly int[] _table;
    private readonly int[] _frontier;
    private readonly int[] _visible;
    private int _count;
    private int _pending;
    private int _ranked;
    private int _repairRevisits;
    private bool _needsSeed;
    private (double Distance, ulong Reference) _last;

    internal HnswScanState(HnswPages pages, TransactionSnapshot snapshot, DatabaseVector query,
        int capacity, int maxVisits, int ef)
    {
        _pages = pages;
        _snapshot = snapshot;
        _query = query;
        _norm = pages.Metric == VectorMetric.Cosine ? VectorDistance.SquaredNorm(query.Components) : -1;
        _maxVisits = maxVisits;
        _ef = ef;
        _rows = new Candidate[capacity];
        _table = new int[2 * capacity];
        _frontier = new int[capacity];
        _visible = new int[capacity];
    }

    internal int UpperVisited { get; private set; }
    internal int BaseVisited { get; private set; }
    internal int Visited => UpperVisited + BaseVisited;
    internal int RepairRevisits => _repairRevisits;
    internal int ReservedBytes => _rows.Length * HnswIndex.ScanBytesPerVisit;
    internal int Steps { get; private set; }
    internal int LateDrops { get; private set; }
    internal int Yielded { get; private set; }
    internal bool StoppedAtBound { get; private set; }
    internal bool Finished { get; private set; }
    internal int Available { get; private set; }

    internal void Open(long entry, int top, CancellationToken token)
    {
        if (entry == 0 || _rows.Length == 0)
        {
            Finished = true;
            StoppedAtBound = entry != 0;
            Steps = 1;
            return;
        }
        for (int layer = top; layer > 0; layer--)
        {
            if (!Descend(ref entry, layer, token)) { return; }
        }
        VisitBase(entry);
        ExploreStep(token);
    }

    // Greedy width one, at most m expansions, exactly as in Search. Only the
    // current layer's lookup survives within this step. Its table, rows and
    // queue arrays become the base continuation when descent finishes.
    private bool Descend(ref long entry, int layer, CancellationToken token)
    {
        int best = 0;
        AdmitUpper(entry, ref best);
        Span<long> links = stackalloc long[_pages.M];
        for (int step = 0; step < _pages.M; step++)
        {
            token.ThrowIfCancellationRequested();
            int prior = best;
            int count = _pages.ReadNeighbors(_rows[prior].Address, layer, links);
            foreach (long link in links[..count])
            {
                if (!AdmitUpper(link, ref best)) { return EndUpperAtBound(); }
            }
            if (prior == best) { break; }
        }
        if (Visited == _maxVisits) { return EndUpperAtBound(); }
        entry = _rows[best].Address;
        for (int i = 0; i < _count; i++) { _table[_frontier[i]] = 0; }
        _count = 0;
        return true;
    }

    private bool AdmitUpper(long address, ref int best)
    {
        int bucket = Find(address);
        if (_table[bucket] != 0) { return true; }
        if (!CanMeasure()) { return false; }
        int index = Measure(address, bucket);
        UpperVisited++;
        _frontier[index] = bucket;
        if (Compare(index, best) < 0) { best = index; }
        return true;
    }

    private bool EndUpperAtBound()
    {
        // A small lifetime budget may end before the base seed. Publish the
        // already scored distinct visible candidates of the current upper layer.
        Finished = StoppedAtBound = true;
        for (int i = 0; i < _count; i++)
        {
            if (_rows[i].Visible) { Push(_visible, ref _ranked, i); }
        }
        Available = _ranked;
        Steps = 1;
        return false;
    }

    internal void ExploreStep(CancellationToken token)
    {
        Steps++;
        int retained = _count;
        if (_needsSeed)
        {
            // Even the whole observed prefix, including the opening head, may
            // have been detached. Resolve the current backbone under this latch.
            _needsSeed = false;
            long tail = _pages.ReadTail();
            if (tail != 0) { VisitBase(tail); }
        }
        Span<long> edges = stackalloc long[2 * _pages.M + 2];
        for (int attempts = 0; attempts < _ef && _pending != 0 && !StoppedAtBound; attempts++)
        {
            token.ThrowIfCancellationRequested();
            int candidate = Pop(_frontier, ref _pending);
            ref var row = ref _rows[candidate];
            row.Pending = false;
            // Within this latch hold a newly discovered edge still names the occupant
            // just measured. Older entries also need to survive physical rollback.
            if (row.Invalidated || (candidate < retained && !_pages.MatchesScanSlot(row.Address, row.Reference, row.Writer))) { continue; }
            if (row.Expanded)
            {
                if (!HasVisitBudget()) { StoppedAtBound = true; break; }
                _repairRevisits++;
            }
            row.Expanded = true;
            int count = _pages.ReadNeighbors(row.Address, 0, edges);
            foreach (long edge in edges[..count])
            {
                if (!VisitBase(edge)) { break; }
            }
        }
        Finished = _pending == 0 || StoppedAtBound;
        Available = Finished ? _ranked : Math.Min(_ef, _ranked);
    }

    private bool VisitBase(long address)
    {
        int bucket = Find(address);
        int previous = _table[bucket] - 1;
        if (previous >= 0 && !_rows[previous].Invalidated) { return true; }
        if (!CanMeasure()) { StoppedAtBound = true; return false; }
        int index = Measure(address, bucket);
        BaseVisited++;
        _rows[index].Pending = true;
        Push(_frontier, ref _pending, index);
        if (_rows[index].Visible) { Push(_visible, ref _ranked, index); }
        return true;
    }

    // Slot allocation invalidates the old entry under the same structure latch,
    // even when rollback + retry reproduces every persisted stamp and coordinate.
    internal void InvalidateSlot(uint address)
    {
        if (_count == 0) { return; }
        int index = _table[Find(address)] - 1;
        if (index >= 0) { _rows[index].Invalidated = true; }
    }

    internal void OnDetach(uint removed, uint older, uint newer)
    {
        if (Finished) { return; }
        int index = _table[Find(removed)] - 1;
        if (index >= 0)
        {
            _rows[index].Invalidated = true;
            _needsSeed = true;
        }
        Requeue(older);
        Requeue(newer);
    }

    // The splice gives these sources a new backbone edge. Re-read each affected
    // expanded source once, without producing a second rank for its cached pair.
    private void Requeue(uint address)
    {
        if (address == 0) { return; }
        int index = _table[Find(address)] - 1;
        if (index < 0) { return; }
        ref var row = ref _rows[index];
        if (!row.Expanded || row.Pending || row.Invalidated) { return; }
        row.Pending = true;
        Push(_frontier, ref _pending, index);
    }

    private bool HasVisitBudget() => Visited < _maxVisits - _repairRevisits;

    private bool CanMeasure() => HasVisitBudget() && _count < _rows.Length;

    private int Find(long address)
    {
        uint hash = unchecked((uint)address * 2654435761u);
        int bucket = (int)(((ulong)hash * (uint)_table.Length) >> 32);
        while (_table[bucket] != 0 && _rows[_table[bucket] - 1].Address != address)
        {
            if (++bucket == _table.Length) { bucket = 0; }
        }
        return bucket;
    }

    private int Measure(long address, int bucket)
    {
        int index = _count++;
        ref var row = ref _rows[index];
        row.Address = checked((uint)address);
        row.Distance = _pages.Measure(address, _query, _norm, out row.Reference, out row.Writer, out ulong deleter, out bool tombstone);
        row.Visible = Visible(row.Writer, deleter, tombstone);
        _table[bucket] = index + 1;
        return index;
    }

    private bool Visible(ulong writer, ulong deleter, bool tombstone)
        => !tombstone && _snapshot.IsVisible(new(writer)) && (deleter == 0 || !_snapshot.IsVisible(new(deleter)));

    internal ReadOnlyMemory<(ulong EntryReference, double Distance)> ReadRanked(int maxCount, CancellationToken token)
    {
        int limit = Math.Min(maxCount, Math.Min(Available, _ef));
        var batch = new (ulong EntryReference, double Distance)[limit];
        int used = 0;
        for (int i = 0; i < limit; i++)
        {
            token.ThrowIfCancellationRequested();
            int candidate = Pop(_visible, ref _ranked);
            Available--;
            ref var row = ref _rows[candidate];
            // This heap contains only reference/distance pairs admitted under
            // the statement snapshot. Returning a copied pair follows no edge.
            var rank = (row.Distance, row.Reference);
            if (Yielded != 0 && rank.CompareTo(_last) < 0)
            {
                LateDrops++;
                continue;
            }
            _last = rank;
            Yielded++;
            batch[used++] = (row.Reference, row.Distance);
        }
        return batch.AsMemory(0, used);
    }

    private int Compare(int left, int right)
    {
        ref var a = ref _rows[left];
        ref var b = ref _rows[right];
        int order = a.Distance.CompareTo(b.Distance);
        if (order == 0) { order = a.Reference.CompareTo(b.Reference); }
        return order == 0 ? a.Address.CompareTo(b.Address) : order;
    }

    private void Push(int[] heap, ref int count, int value)
    {
        int child = count++;
        while (child > 0)
        {
            int parent = (child - 1) / 2;
            if (Compare(heap[parent], value) <= 0) { break; }
            heap[child] = heap[parent];
            child = parent;
        }
        heap[child] = value;
    }

    private int Pop(int[] heap, ref int count)
    {
        int first = heap[0];
        int value = heap[--count];
        int parent = 0;
        while (parent < count / 2)
        {
            int child = parent * 2 + 1;
            if (child + 1 < count && Compare(heap[child + 1], heap[child]) < 0) { child++; }
            if (Compare(value, heap[child]) <= 0) { break; }
            heap[parent] = heap[child];
            parent = child;
        }
        heap[parent] = value;
        return first;
    }

    private sealed class DebugView
    {
        public DebugView(HnswScanState value) { }
    }
}
