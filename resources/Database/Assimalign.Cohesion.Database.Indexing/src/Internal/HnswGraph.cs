using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal readonly record struct HnswWork(int Layers, int Expanded, int MaxLayerVisited, int DistanceEvaluations, int TombstonesTraversed, int Visited);

// Each operation holds the structure latch. No mutable graph state lives on this handle.
[DebuggerDisplay("HnswGraph")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class HnswGraph
{
    private readonly HnswPages _pages;

    internal HnswGraph(HnswPages pages)
    {
        _pages = pages;
    }

    internal static int CandidateBytesForTest => Unsafe.SizeOf<Candidate>();

    internal static int AssignLevel(ulong reference, int m)
    {
        // Both graph formats use the same SplitMix64 finalizer and increment.
        // Each trailing zero base-m digit promotes one layer.
        ulong hash = unchecked(reference + 0x9e3779b97f4a7c15UL);
        hash = unchecked((hash ^ (hash >> 30)) * 0xbf58476d1ce4e5b9UL);
        hash = unchecked((hash ^ (hash >> 27)) * 0x94d049bb133111ebUL);
        hash ^= hash >> 31;
        int level = 0;
        while (level < HnswPages.MaximumLevel && hash % (uint)m == 0)
        {
            level++;
            hash /= (uint)m;
        }
        return level;
    }

    internal ReadOnlyMemory<VectorMatch> Search(DatabaseVector query, int k, int ef,
        TransactionSnapshot snapshot, CancellationToken cancellationToken, out HnswWork work)
    {
        work = default;
        cancellationToken.ThrowIfCancellationRequested();
        if (k == 0)
        {
            return ReadOnlyMemory<VectorMatch>.Empty;
        }
        var (entry, top) = _pages.ReadHead();
        if (entry == 0)
        {
            return ReadOnlyMemory<VectorMatch>.Empty;
        }
        double queryNorm = SquaredNorm(query.Components);
        for (int layer = top; layer > 0; layer--)
        {
            entry = Explore(query, queryNorm, entry, layer, 1, _pages.M, 0, snapshot, null, cancellationToken, ref work)[0].Page;
            _pages.BetweenSearchLayersForTest?.Invoke();
        }
        var results = new TopKHeap<VectorMatch, VectorMatchComparer>(Math.Min(k, ef));
        Explore(query, queryNorm, entry, 0, ef, ef, 0, snapshot, results, cancellationToken, ref work);
        return results.Finish();
    }

    // Allocation has appended the new node to the level-zero insertion chain.
    // Exclude that node until all its navigational links have been chosen. While a maintenance walk
    // runs, its bound excludes the elements that the walk removes.
    internal HnswWork Link(StorageTransaction bracket, long page, ulong reference, DatabaseVector vector, int level,
        ulong? walkBound, CancellationToken cancellationToken)
    {
        HnswWork work = default;
        cancellationToken.ThrowIfCancellationRequested();
        _pages.AfterLinkStepForTest?.Invoke();
        var (entry, top) = _pages.ReadHead();
        if (entry != 0)
        {
            double queryNorm = SquaredNorm(vector.Components);
            var insertion = new InsertWorkspace(_pages, page, reference, vector, queryNorm);
            Span<int> selected = stackalloc int[2 * _pages.M];
            Span<long> links = stackalloc long[2 * _pages.M];
            for (int layer = top; layer >= 0; layer--)
            {
                bool connect = layer <= level;
                int width = connect ? _pages.EfConstruction : 1;
                var nearest = Explore(vector, queryNorm, entry, layer, width, connect ? width : _pages.M,
                    page, null, null, cancellationToken, ref work);
                entry = nearest[0].Page;
                if (connect)
                {
                    int capacity = layer == 0 ? 2 * _pages.M : _pages.M;
                    if (walkBound is { } bound) { nearest = Survivors(nearest, bound); }
                    int count = insertion.ChooseForward(nearest, selected[..capacity]);
                    // Keep the chosen ranks so each reverse proposal can reuse its forward distance.
                    for (int i = 0; i < count; i++) { links[i] = nearest[selected[i]].Page; }
                    _pages.SetNeighbors(bracket, page, layer, links[..count]);
                    _pages.AfterLinkStepForTest?.Invoke();
                    foreach (int rank in selected[..count])
                    {
                        insertion.AddReverse(bracket, nearest[rank], layer, capacity);
                    }
                    _pages.AfterLinkStepForTest?.Invoke();
                }
            }
            work = work with { DistanceEvaluations = work.DistanceEvaluations + insertion.Comparisons };
        }
        if (entry == 0 || level > top)
        {
            _pages.SetEntry(bracket, page, level);
            _pages.AfterLinkStepForTest?.Invoke();
        }
        return work;
    }

    private Candidate[] Survivors(ReadOnlySpan<Candidate> nearest, ulong bound)
    {
        var survivors = new List<Candidate>(nearest.Length);
        foreach (var candidate in nearest)
        {
            if (!_pages.ExcludeFromRepair(candidate.Page, bound)) { survivors.Add(candidate); }
        }
        return [.. survivors];
    }

    // Rebuild each contaminated navigation list from a bounded construction
    // search seeded at its own vertex and at the highest surviving vertex.
    // The insertion-order chain is repaired separately by the detach step.
    // True when it searched.
    internal bool Repair(StorageTransaction bracket, long source, HnswPages.ElementState state,
        ulong bound, long best, CancellationToken token)
    {
        bool dead = HnswPages.ExcludeFromRepair(state.Tombstone, state.Deleter, bound);
        if (state.PreviousVersion != 0 && (dead || _pages.ExcludeFromRepair(state.PreviousVersion, bound)))
        { _pages.ClearPrevious(bracket, source); }

        Span<long> links = stackalloc long[2 * _pages.M + 2];
        Span<int> selected = stackalloc int[2 * _pages.M];
        DatabaseVector? query = null;
        InsertWorkspace? workspace = null;
        double norm = -1;
        for (int layer = _pages.ReadLevel(source); layer >= 0; layer--)
        {
            token.ThrowIfCancellationRequested();
            int count = _pages.ReadNeighbors(source, layer, links, includeChain: !dead);
            if (dead)
            {
                if (count != 0) { _pages.SetNeighbors(bracket, source, layer, []); }
                continue;
            }
            bool affected = false;
            foreach (long neighbor in links[..count])
            {
                if (_pages.ExcludeFromRepair(neighbor, bound)) { affected = true; break; }
            }
            if (!affected) { continue; }
            if (query is null)
            {
                var row = new float[_pages.Dimension];
                _pages.CopyVector(source, row, out norm);
                query = DatabaseVector.Create(row);
                workspace = new InsertWorkspace(_pages, source, state.Reference, query, norm);
            }
            HnswWork work = default;
            int ef = _pages.EfConstruction;
            var nearest = Explore(query, norm, source, layer, ef, ef, source, null, null, token,
                ref work, repairBound: bound, additionalSeed: best);
            int capacity = layer == 0 ? 2 * _pages.M : _pages.M;
            int chosen = workspace!.ChooseForward(nearest, selected[..capacity]);
            for (int i = 0; i < chosen; i++) { links[i] = nearest[selected[i]].Page; }
            _pages.SetNeighbors(bracket, source, layer, links[..chosen]);
        }
        return query is not null;
    }

    // One ordered beam contains both expanded and pending candidates. Displacing its
    // last member never leaves a stale entry in a separate frontier. The cursor may
    // move backwards only when an insertion puts a new pending candidate before it.
    private ReadOnlySpan<Candidate> Explore(DatabaseVector query, double queryNorm, long entry, int layer, int width, int expansionLimit,
        long exclude, TransactionSnapshot? snapshot, TopKHeap<VectorMatch, VectorMatchComparer>? results,
        CancellationToken cancellationToken, ref HnswWork work, ulong? repairBound = null, long additionalSeed = 0)
    {
        var beam = new Candidate[width];
        int count = 0, cursor = 0;
        int visitedCount = 0, expanded = 0, tombstones = 0;
        // Positive page addresses leave zero available as the empty slot. At most
        // one seed plus degree times the expansion limit enter this table, at load <= 1/2.
        int degreeLimit = layer == 0 ? 2 * _pages.M + 2 : _pages.M;
        int visitedLimit = (additionalSeed == 0 ? 1 : 2) + degreeLimit * expansionLimit;
        var visited = new long[BitOperations.RoundUpToPowerOf2((uint)(2 * visitedLimit))];
        int mask = visited.Length - 1;
        int shift = 32 - BitOperations.Log2((uint)visited.Length);
        Span<long> links = stackalloc long[degreeLimit];
        Visit(entry);
        if (additionalSeed != 0 && additionalSeed != entry) { Visit(additionalSeed); }
        while (cursor < count && expanded < expansionLimit)
        {
            ref Candidate next = ref beam[cursor++];
            if (next.Expanded)
            {
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            next.Expanded = true;
            expanded++;
            if (next.Tombstone)
            {
                tombstones++;
            }
            int degree = _pages.ReadNeighbors(next.Page, layer, links);
            foreach (long neighbor in links[..degree])
            {
                if (neighbor != exclude)
                {
                    Visit(neighbor);
                }
            }
        }
        work = new(work.Layers + 1, work.Expanded + expanded, Math.Max(work.MaxLayerVisited, visitedCount),
            work.DistanceEvaluations + visitedCount, work.TombstonesTraversed + tombstones, work.Visited + visitedCount);
        if (repairBound.HasValue)
        {
            for (int i = 0; i < count; i++)
            {
                if (beam[i].Page != exclude) { continue; }
                Array.Copy(beam, i + 1, beam, i, --count - i);
                break;
            }
        }
        return beam.AsSpan(0, count);

        void Visit(long page)
        {
            int slot = (int)(unchecked((uint)page * 2654435761u) >> shift);
            while (visited[slot] != 0)
            {
                if (visited[slot] == page)
                {
                    return;
                }
                slot = (slot + 1) & mask;
            }
            visited[slot] = page;
            visitedCount++;
            double distance = _pages.Measure(page, query, queryNorm, out ulong reference, out ulong writer, out ulong deleter, out bool tombstone);
            if (repairBound.HasValue && HnswPages.ExcludeFromRepair(tombstone, deleter, repairBound.Value)) { return; }
            bool deleted = tombstone || (deleter != 0 && snapshot is not null && snapshot.IsVisible(new(deleter)));
            if (results is not null && !deleted && snapshot!.IsVisible(new(writer)))
            {
                results.Consider(new(reference, distance));
            }

            var candidate = new Candidate(page, reference, distance, deleted);
            if (count == width && candidate.CompareTo(beam[count - 1]) >= 0)
            {
                return;
            }
            int left = 0, right = count;
            while (left < right)
            {
                int middle = (left + right) >> 1;
                if (candidate.CompareTo(beam[middle]) < 0) { right = middle; }
                else { left = middle + 1; }
            }
            count = Math.Min(count + 1, width);
            Array.Copy(beam, left, beam, left + 1, count - left - 1);
            beam[left] = candidate;
            cursor = Math.Min(cursor, left);
        }
    }

    private double SquaredNorm(ReadOnlySpan<float> vector) =>
        _pages.Metric == VectorMetric.Cosine ? VectorDistance.SquaredNorm(vector) : -1;

    // All copies and cached distances die with this insertion. A reverse list's
    // endpoints already have the total order established by forward selection.
    [DebuggerDisplay("HNSW insertion workspace")]
    [DebuggerTypeProxy(typeof(DebugView))]
    private sealed class InsertWorkspace
    {
        private readonly HnswPages _pages;
        private readonly long _target;
        private readonly ulong _reference;
        private readonly VectorMetric _metric;
        private readonly float[] _coordinates;
        private readonly double[] _norms;
        private readonly long[] _links;
        private readonly Candidate[] _ranks;
        private readonly int _capacity;
        private readonly int _dimension;
        private Candidate _proposal;
        private double _sourceNorm;
        private ulong _loadedRows;
        private ulong _measuredRanks;

        internal InsertWorkspace(HnswPages pages, long target, ulong reference, DatabaseVector vector, double targetNorm)
        {
            _pages = pages;
            _target = target;
            _reference = reference;
            _metric = pages.Metric;
            _capacity = 2 * pages.M;
            _dimension = pages.Dimension;
            _coordinates = new float[(_capacity + 2) * _dimension];
            _norms = new double[_capacity + 1];
            vector.Components.CopyTo(Row(_capacity));
            _norms[_capacity] = targetNorm;
            _links = new long[_capacity];
            _ranks = new Candidate[_capacity];
        }

        internal int Comparisons { get; private set; }

        internal int ChooseForward(ReadOnlySpan<Candidate> nearest, Span<int> chosen)
        {
            int count = Math.Min(chosen.Length, nearest.Length);
            if (nearest.Length <= count)
            {
                for (int i = 0; i < count; i++) { chosen[i] = i; }
                return count;
            }

            int used = 0;
            for (int i = 0; i < nearest.Length && used < count; i++)
            {
                // A rejected candidate's row can be overwritten immediately. Accepted
                // rows survive until all later candidates have compared against them.
                ReadRow(nearest[i].Page, used);
                var point = Row(used);
                double norm = _norms[used];
                bool diverse = true;
                for (int prior = 0; prior < used; prior++)
                {
                    if (Separation(point, norm, prior) < nearest[i].Distance)
                    {
                        diverse = false;
                        break;
                    }
                }
                if (diverse) { chosen[used++] = i; }
            }
            int diverseCount = used, at = 0;
            for (int i = 0; used < count; i++)
            {
                if (at < diverseCount && chosen[at] == i) { at++; }
                else { chosen[used++] = i; }
            }
            chosen.Sort();
            return used;
        }

        internal void AddReverse(StorageTransaction bracket, Candidate source, int layer, int capacity)
        {
            int count = _pages.ReadNeighbors(source.Page, layer, _links, includeChain: false);
            if (count == 0)
            {
                _links[0] = _target;
                _pages.SetNeighbors(bracket, source.Page, layer, _links.AsSpan(0, 1));
                return;
            }

            // The last two rows hold the target and source. All separation
            // comparisons can then address coordinates and norms uniformly.
            var origin = Row(_capacity + 1);
            _pages.CopyVector(source.Page, origin, out _sourceNorm);
            _loadedRows = 0;
            _measuredRanks = 0;
            _proposal = new Candidate(_target, _reference, source.Distance, false);
            int insertion = FindInsertion(count);
            if (count < capacity)
            {
                Array.Copy(_links, insertion, _links, insertion + 1, count - insertion);
                _links[insertion] = _target;
                _pages.SetNeighbors(bracket, source.Page, layer, _links.AsSpan(0, count + 1));
                return;
            }

            int dropped = FindRejected(count, insertion);
            if (dropped == insertion) { return; }
            // The indices refer to the sorted union. Remove the victim before
            // inserting the proposal so the live list never exceeds its capacity.
            if (dropped < insertion)
            {
                Array.Copy(_links, dropped + 1, _links, dropped, insertion - dropped - 1);
                _links[insertion - 1] = _target;
            }
            else
            {
                Array.Copy(_links, insertion, _links, insertion + 1, dropped - insertion - 1);
                _links[insertion] = _target;
            }
            _pages.SetNeighbors(bracket, source.Page, layer, _links.AsSpan(0, count));
        }

        private int FindInsertion(int count)
        {
            if (_proposal.CompareTo(Rank(count - 1)) > 0) { return count; }
            int left = 0, right = count - 1;
            while (left < right)
            {
                int middle = (left + right) >> 1;
                if (_proposal.CompareTo(Rank(middle)) < 0) { right = middle; }
                else { left = middle + 1; }
            }
            return left;
        }

        private int FindRejected(int count, int insertion)
        {
            // Greedy diversity accepts a rank exactly when none of its previously
            // accepted ranks occludes it. Filling with the nearest rejects therefore
            // removes the farthest reject from this ordered union of C + 1 endpoints.
            // Ranks only depend on smaller ranks. With C <= 32 the recursion
            // fits 33 frames and two bit masks represent all resolved memberships.
            ulong known = 1, accepted = 1;
            for (int rank = count; rank > 0; rank--)
            {
                if (!IsDiverse(rank, insertion, ref known, ref accepted)) { return rank; }
            }
            return count;
        }

        private bool IsDiverse(int rank, int insertion, ref ulong known, ref ulong accepted)
        {
            ulong bit = 1UL << rank;
            if ((known & bit) == 0)
            {
                int row = RowAt(rank, insertion);
                double radius = Rank(row).Distance;
                var point = Row(row);
                double norm = _norms[row];
                for (int prior = 0; prior < rank; prior++)
                {
                    ulong priorBit = 1UL << prior;
                    if (((known & ~accepted) & priorBit) != 0) { continue; }
                    int priorRow = RowAt(prior, insertion);
                    EnsureRow(priorRow);
                    if (Separation(point, norm, priorRow) < radius &&
                        ((accepted & priorBit) != 0 || IsDiverse(prior, insertion, ref known, ref accepted)))
                    {
                        known |= bit;
                        return false;
                    }
                }
                known |= bit;
                accepted |= bit;
            }
            return (accepted & bit) != 0;
        }

        private int RowAt(int rank, int insertion) =>
            rank < insertion ? rank : rank == insertion ? _capacity : rank - 1;

        private Candidate Rank(int row)
        {
            if (row == _capacity) { return _proposal; }
            ulong bit = 1UL << row;
            if ((_measuredRanks & bit) == 0)
            {
                EnsureRow(row);
                Comparisons++;
                double distance = VectorDistance.Measure(_metric, Row(_capacity + 1), Row(row), _sourceNorm, _norms[row]);
                _ranks[row] = _ranks[row] with { Distance = distance };
                _measuredRanks |= bit;
            }
            return _ranks[row];
        }

        private void EnsureRow(int row)
        {
            if (row == _capacity) { return; }
            ulong bit = 1UL << row;
            if ((_loadedRows & bit) == 0)
            {
                ulong reference = ReadRow(_links[row], row);
                _ranks[row] = new Candidate(_links[row], reference, 0, false);
                _loadedRows |= bit;
            }
        }

        private ulong ReadRow(long element, int row)
        {
            var coordinates = Row(row);
            return _pages.CopyVector(element, coordinates, out _norms[row]);
        }

        private Span<float> Row(int index) => _coordinates.AsSpan(index * _dimension, _dimension);

        private double Separation(ReadOnlySpan<float> point, double norm, int prior)
        {
            Comparisons++;
            return VectorDistance.Measure(_metric, point, Row(prior), norm, _norms[prior]);
        }

        private sealed class DebugView
        {
            public DebugView(InsertWorkspace target) { }
        }
    }

    private record struct Candidate(long Page, ulong Reference, double Distance, bool Tombstone)
    {
        public bool Expanded { get; set; }

        public readonly int CompareTo(Candidate other)
        {
            int result = Distance.CompareTo(other.Distance);
            if (result != 0) { return result; }
            result = Reference.CompareTo(other.Reference);
            return result != 0 ? result : Page.CompareTo(other.Page);
        }
    }

    private sealed class DebugView
    {
        public DebugView(HnswGraph target) { }
    }
}
