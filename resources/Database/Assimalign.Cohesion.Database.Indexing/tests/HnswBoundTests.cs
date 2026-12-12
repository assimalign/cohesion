using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswBoundTests
{
    private readonly ITestOutputHelper _output;

    public HnswBoundTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: per-layer construction and query work stay bounded as the graph grows")]
    public async Task Search_GrowingGraph_ShouldRespectVisitedAndExpansionBudgets()
    {
        HnswGraph.CandidateBytesForTest.ShouldBe(32);
        const int m = 4, efConstruction = 12, efSearch = 8;
        const int baseCapacity = 2 * m, baseDegree = baseCapacity + 2;
        await using var harness = new IndexTestHarness();
        harness.Storage.BufferPoolCapacity = 4096;
        var manager = HnswIndexManager.Create(harness.IndexManager);
        var ddl = await harness.BeginAsync();
        var graph = await manager.CreateIndexAsync(ddl, HnswTestModel.Owner, HnswTestModel.Name, 1, VectorMetric.L1, m, efConstruction);
        await harness.CommitAsync(ddl);
        var writer = PostingTestModel.View(10);
        var query = HnswTestModel.Point(137.5f);
        HnswWork work = default;
        graph.WorkMeasuredForTest = measured => work = measured;
        int inserted = 0;
        foreach (int count in new[] { 256, 4096 })
        {
            // Use the same m/ef limits, measuring once the graph exceeds the layer budget.
            foreach (var chunk in Enumerable.Range(inserted, count - inserted).Chunk(64))
            {
                using var bracket = harness.Storage.BeginTransaction();
                foreach (int id in chunk)
                {
                    await graph.InsertAsync(bracket, writer, (ulong)id, HnswTestModel.Point(id));
                    work.MaxLayerVisited.ShouldBeLessThanOrEqualTo(1 + baseDegree * efConstruction);
                    work.Expanded.ShouldBeLessThanOrEqualTo(work.Layers * efConstruction);
                    // Each selected back-link may score and diversify a full old list
                    // plus its new candidate. All pairwise comparisons are local.
                    int candidates = baseCapacity + 1;
                    int reverseChecks = candidates + candidates * baseCapacity;
                    int perLayer = 1 + baseDegree * efConstruction + efConstruction * baseCapacity + baseCapacity * reverseChecks;
                    work.DistanceEvaluations.ShouldBeLessThanOrEqualTo(work.Layers * perLayer);
                }
                bracket.Commit();
            }
            _output.WriteLine($"count={count} insert={work}");
            graph.Search(writer, query, int.MaxValue, efSearch).Length.ShouldBe(efSearch);
            work.Layers.ShouldBeGreaterThan(0);
            work.Expanded.ShouldBeInRange(1, (work.Layers - 1) * m + efSearch);
            work.MaxLayerVisited.ShouldBeInRange(1, 1 + baseDegree * efSearch);
            work.DistanceEvaluations.ShouldBeInRange(1, (work.Layers - 1) * (1 + m * m) + 1 + baseDegree * efSearch);
            work.Visited.ShouldBe(work.DistanceEvaluations);
            _output.WriteLine($"count={count} search={work}");
            inserted = count;
        }
    }
}
