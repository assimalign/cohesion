using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

internal static class HnswTestModel
{
    internal const ulong Owner = 93;
    internal const string Name = "points";

    internal static async Task<(HnswIndexManager Manager, HnswIndex Index)> CreateAsync(
        IndexTestHarness harness, int dimension = 1, VectorMetric metric = VectorMetric.L2)
    {
        var manager = HnswIndexManager.Create(harness.IndexManager);
        var creator = await harness.BeginAsync();
        var index = await manager.CreateIndexAsync(creator, Owner, Name, dimension, metric);
        await harness.CommitAsync(creator);
        return (manager, index);
    }

    internal static DatabaseVector Point(float coordinate) => DatabaseVector.Create([coordinate]);

    internal static long FinishPrune(HnswIndex index, TransactionSequence bound, CancellationToken token = default)
    {
        long removed = 0;
        for (int grant = 0; grant < 16_384; grant++)
        {
            var step = index.Prune(bound, token);
            removed += step.Removed;
            if (step.IsCompleted) { return removed; }
        }
        throw new ShouldAssertException("Prune did not complete within the small fixture's grant limit.");
    }

    // The expected references come from the fixture's committed operations. Resolve them
    // independently of graph traversal, then check the chain, all navigational layers,
    // degree caps and every target's identity against those same live addresses.
    internal static void AssertRepaired(HnswIndex index, IEnumerable<ulong> expected)
    {
        var pages = index.Pages;
        var addresses = expected.ToDictionary(reference => pages.ReadLatest(reference), reference => reference);
        var (entry, top) = pages.ReadHead();
        if (addresses.Count == 0)
        {
            entry.ShouldBe(0L);
            top.ShouldBe(0);
            pages.ReadTail().ShouldBe(0L);
            return;
        }

        var found = new HashSet<long>();
        var links = new long[2 * pages.M + 2];
        long newer = 0;
        for (long element = pages.ReadTail(); element != 0;)
        {
            found.Add(element).ShouldBeTrue();
            addresses.ContainsKey(element).ShouldBeTrue();
            var state = pages.WalkBack(element, newer);
            state.Reference.ShouldBe(addresses[element]);
            state.Tombstone.ShouldBeFalse();
            state.Deleter.ShouldBe(0UL);
            int level = HnswGraph.AssignLevel(state.Reference, pages.M);
            pages.ReadLevel(element).ShouldBe(level);
            for (int layer = 0; layer <= level; layer++)
            {
                int degree = pages.ReadNeighbors(element, layer, links, includeChain: false);
                degree.ShouldBeLessThanOrEqualTo(layer == 0 ? 2 * pages.M : pages.M);
                var neighbors = new HashSet<long>();
                for (int i = 0; i < degree; i++)
                {
                    neighbors.Add(links[i]).ShouldBeTrue();
                    addresses.ContainsKey(links[i]).ShouldBeTrue($"node {element}, level {layer}, neighbor {links[i]}");
                    HnswGraph.AssignLevel(addresses[links[i]], pages.M).ShouldBeGreaterThanOrEqualTo(layer);
                }
            }
            newer = element;
            element = state.Older;
        }
        found.Count.ShouldBe(addresses.Count);
        addresses.ContainsKey(entry).ShouldBeTrue();
        top.ShouldBe(addresses.Values.Max(reference => HnswGraph.AssignLevel(reference, pages.M)));
        HnswGraph.AssignLevel(addresses[entry], pages.M).ShouldBe(top);
        Walk(index).ShouldBe(addresses.Values.Order());
    }

    // This exhaustive physical walk belongs only to the test oracle. Check the ids of every
    // committed vertex and open every neighbor, including edges excluded from ANN results.
    internal static List<ulong> Walk(HnswIndex index)
    {
        var pages = index.Pages;
        var found = new List<ulong>();
        var visited = new HashSet<long>();
        var pending = new Queue<long>();
        var edges = new long[2 * pages.M + 2];
        long entry = pages.ReadHead().Entry;
        if (entry != 0) { pending.Enqueue(entry); }
        while (pending.TryDequeue(out long address))
        {
            if (!visited.Add(address)) { continue; }
            var state = pages.ReadState(address);
            found.Add(state.Reference);
            int level = HnswGraph.AssignLevel(state.Reference, pages.M);
            for (int layer = 0; layer <= level; layer++)
            {
                int count = pages.ReadNeighbors(address, layer, edges);
                for (int i = 0; i < count; i++)
                {
                    edges[i].ShouldBeGreaterThan(0);
                    if (layer == 0) { pending.Enqueue(edges[i]); }
                    else
                    {
                        var neighbor = pages.ReadState(edges[i]);
                        HnswGraph.AssignLevel(neighbor.Reference, pages.M).ShouldBeGreaterThanOrEqualTo(layer);
                    }
                }
            }
        }
        found.Sort();
        return found;
    }
}
