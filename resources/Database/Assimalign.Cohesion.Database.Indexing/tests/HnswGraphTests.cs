using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswGraphTests
{
    // Adding the format's unsigned mixing increment to this input yields zero.
    private const ulong topReference = 0x61c8864680b583ebUL;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: format-one level assignment is stable at unsigned boundaries")]
    [InlineData(0UL, 16, 0)]
    [InlineData(6UL, 4, 6)]
    [InlineData(6UL, 16, 3)]
    [InlineData(15UL, 7, 3)]
    [InlineData(ulong.MaxValue, 16, 1)]
    [InlineData(topReference, 16, 31)]
    public void AssignLevel_FixedReferences_ShouldMatchFormatOne(ulong reference, int m, int expected)
    {
        HnswGraph.AssignLevel(reference, m).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: replay restores ordered upper links and reciprocal connections")]
    public async Task InsertAsync_ReplayAfterRollback_ShouldReproduceOrderedLinksAtEveryLevel()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        // Two nodes reach layer three, three reach layer two, and layer one overflows.
        ulong[] references = [topReference, 6UL, 160UL, 0UL, .. Enumerable.Range(200, 2048)
            .Select(i => (ulong)i).Where(r => HnswGraph.AssignLevel(r, 16) == 1).Take(32)];
        var vectors = references.Select((reference, i) => (reference, Vector: HnswTestModel.Point(i * 41 % 127)))
            .ToDictionary(item => item.reference, item => item.Vector);
        var first = await harness.BeginAsync();
        foreach (ulong reference in references) { await index.InsertAsync(first, reference, vectors[reference]); }
        var before = ReadLinks(index, vectors);
        await harness.RollbackAsync(first);
        index.Pages.ReadHead().Entry.ShouldBe(0);

        var replay = await harness.BeginAsync();
        foreach (ulong reference in references) { await index.InsertAsync(replay, reference, vectors[reference]); }
        await harness.CommitAsync(replay);

        ReadLinks(index, vectors).ShouldBe(before);
        before.Where(edge => edge.Level == 3).ShouldBe([(topReference, 3, 6UL), (6UL, 3, topReference)]);
        before.Count(edge => edge.Level == 2).ShouldBe(6);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a full reverse list admits a farther neighbor in a new direction")]
    public async Task InsertAsync_OverflowingReverseList_ShouldPreserveTheOnlyRouteInANewDirection()
    {
        await using var harness = new IndexTestHarness();
        var manager = HnswIndexManager.Create(harness.IndexManager);
        var creation = await harness.BeginAsync();
        var index = await manager.CreateIndexAsync(creation, HnswTestModel.Owner, HnswTestModel.Name,
            1, VectorMetric.L2, m: 4, efConstruction: 64);
        await harness.CommitAsync(creation);
        var writer = await harness.BeginAsync();
        for (ulong reference = 0; reference <= 8; reference++)
        {
            await index.InsertAsync(writer, reference, HnswTestModel.Point(reference));
        }

        await index.InsertAsync(writer, 9, HnswTestModel.Point(-10));
        await harness.CommitAsync(writer);

        long origin = index.Pages.ReadLatest(0);
        long[] navigational = new long[8];
        index.Pages.ReadNeighbors(origin, 0, navigational, includeChain: false).ShouldBe(8);
        navigational.ShouldContain(index.Pages.ReadLatest(9));
    }

    private static (ulong Source, int Level, ulong Target)[] ReadLinks(HnswIndex index, Dictionary<ulong, DatabaseVector> vectors)
    {
        var edges = new List<(ulong, int, ulong)>();
        var pages = index.Pages;
        pages.Latch.EnterRead();
        try
        {
            var (entry, top) = pages.ReadHead();
            top.ShouldBe(31);
            pages.ReadState(entry).Reference.ShouldBe(topReference);
            Span<long> neighbors = stackalloc long[2 * pages.M + 2];
            foreach (var (source, vector) in vectors)
            {
                long address = pages.ReadLatest(source);
                int level = HnswGraph.AssignLevel(source, pages.M);
                for (int layer = 0; layer <= level; layer++)
                {
                    int degree = pages.ReadNeighbors(address, layer, neighbors, includeChain: false);
                    degree.ShouldBeLessThanOrEqualTo(layer == 0 ? 2 * pages.M : pages.M);
                    var order = new List<VectorMatch>();
                    foreach (long target in neighbors[..degree])
                    {
                        ulong reference = pages.ReadState(target).Reference;
                        reference.ShouldNotBe(source);
                        HnswGraph.AssignLevel(reference, pages.M).ShouldBeGreaterThanOrEqualTo(layer);
                        order.Add(new(reference, VectorDistance.Measure(pages.Metric, vector, vectors[reference])));
                        edges.Add((source, layer, reference));
                    }
                    order.ShouldBe(order.Distinct().OrderBy(match => match.Distance).ThenBy(match => match.EntryReference).ToArray());
                }
            }
        }
        finally { pages.Latch.ExitRead(); }
        return edges.ToArray();
    }
}
