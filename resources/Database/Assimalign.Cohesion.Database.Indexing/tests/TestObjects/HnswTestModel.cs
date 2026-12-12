using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Indexing.Internal;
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
