using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed partial class HnswRecallTests
{
    private const int seed = 1627;
    private readonly ITestOutputHelper _output;

    public HnswRecallTests(ITestOutputHelper output) { _output = output; }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: held-out clustered queries agree with exact nearest neighbors")]
    [InlineData(VectorMetric.L2, "5CE5C52C526AB26C310AF4A80F3A2BCA7462571451C7B607722FAA05FF926C2F")]
    [InlineData(VectorMetric.Cosine, "BD433DA36AA1CD7A63969B6E719BB2EF116DE36223E8B0689DA08925BAB4F3F9")]
    [InlineData(VectorMetric.InnerProduct, "A99550552B6FDAC8B5D07F59925ECC8D9C4DAB01437BBC4AF12F962AB0B0D328")]
    [InlineData(VectorMetric.L1, "F7847DB8A03450ADF47D18D61BBD4CDBB4213D9A9581B91E0727E23B64B1B85F")]
    public Task Search_ClusteredPoints_ShouldRecoverExactNeighbors(VectorMetric metric, string expectedPageHash)
        => MeasureAsync(metric, count: 512, queries: 32, deleteHalf: false, expectedPageHash);

    [HnswLongRecallTheory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: recall at ten on 50,000 clustered 128D points")]
    [InlineData(VectorMetric.L2, "BEBEC0693D2F5597A4DD365D318AE10404C8E60E36F82CEE2D18B8C501C300FD")]
    [InlineData(VectorMetric.Cosine, "86F0DDF23BF77899EA831750F63F5737C9B3DA533291F0EE867E6AAC988FBF2C")]
    [Trait("Category", "LongRunning")]
    public Task Search_LargeClusteredGraph_ShouldReachTargetRecall(VectorMetric metric, string expectedPageHash)
        => MeasureAsync(metric, count: 50_000, queries: 200, deleteHalf: false, expectedPageHash);

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: purging half the points removes all tombstone expansions")]
    public Task Search_HalfDeletedGraph_ShouldFindOnlySurvivingNeighbors()
        => MeasureAsync(VectorMetric.L2, count: 512, queries: 32, deleteHalf: true);

    [HnswLongRecallTheory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: filtered and half-deleted recall at ten on a 50,000-point graph")]
    [InlineData(50_000, 200)]
    [Trait("Category", "LongRunning")]
    public Task Search_FilteredAndHalfDeletedLargeGraph_ShouldMeasureRecallAgainstPassingSubset(int count, int queries)
        => MeasureAsync(VectorMetric.L2, count, queries, deleteHalf: true, measureFilters: true);

    private async Task MeasureAsync(VectorMetric metric, int count, int queries, bool deleteHalf, string? expectedPageHash = null, bool measureFilters = false)
    {
        // The tail is held out before building the graph. Each query is a fresh draw from the
        // same eight clusters, independent of the points scored by either search.
        var (_, samples) = ClusteredVectorData.Create(seed, count + queries);
        var candidates = samples[..count];
        await using var harness = new IndexTestHarness();
        harness.Storage.BufferPoolCapacity = Math.Min(65_536, count * 2 + 64);
        var (_, index) = await HnswTestModel.CreateAsync(harness, 128, metric);
        var snapshot = PostingTestModel.View(10);
        long insertVisits = 0, insertExpansions = 0, insertDistances = 0;
        index.WorkMeasuredForTest = work =>
        {
            insertVisits += work.Visited;
            insertExpansions += work.Expanded;
            insertDistances += work.DistanceEvaluations;
        };
        var build = Stopwatch.StartNew();
        await InsertPointsAsync(harness, index, snapshot, candidates);
        build.Stop();
        if (expectedPageHash is not null)
        {
            // Compare the physical graph with the reference build, including the entry
            // point, dictionary, ordered neighbors and MVCC fields on every owner page.
            // This also pins physical packing order within a split dictionary leaf.
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> address = stackalloc byte[sizeof(long)];
            var pages = harness.Storage.GetOwnerIndexPages(HnswTestModel.Owner);
            foreach (var page in pages.OrderBy(id => (long)id))
            {
                BinaryPrimitives.WriteInt64LittleEndian(address, (long)page);
                using var pin = harness.Storage.PageManager.GetPage(page);
                digest.AppendData(address);
                digest.AppendData(pin.Page.AsBodySpan());
            }
            string hash = Convert.ToHexString(digest.GetHashAndReset());
            _output.WriteLine($"buildMetric={metric} ownerPages={pages.Count} pageHash={hash} insertVisits={insertVisits} " +
                $"insertExpansions={insertExpansions} insertDistances={insertDistances}");
            hash.ShouldBe(expectedPageHash);
        }
        if (measureFilters)
        {
            await MeasureFiltersAsync(index, snapshot, candidates, samples[count..]);
        }
        if (deleteHalf)
        {
            snapshot = PostingTestModel.View(20);
            var dead = candidates.Where(item => item.EntryReference % 2 == 0).ToArray();
            await DeleteAndPruneAsync(harness, index, snapshot, dead, count);
            candidates = candidates.Where(item => item.EntryReference % 2 != 0).ToArray();
        }

        var exact = new VectorMatch[queries][];
        for (int i = 0; i < queries; i++)
        {
            var nearest = await ExactVectorSearch.FindNearestAsync(metric, samples[count + i].Vector, 10, candidates.ToAsyncEnumerable());
            exact[i] = nearest.ToArray();
        }

        // Use a single graph and exact oracle for the whole sweep. Count repeated addresses
        // once per layer, as each layer owns its own visited set and incurs another page read.
        int[] breadths = [40, 64, 100, 200, 400];
        double defaultRecall = 0;
        foreach (int breadth in breadths)
        {
            long visited = 0, tombstones = 0, searchTicks = 0;
            int correct = 0;
            index.WorkMeasuredForTest = work =>
            {
                visited += work.Visited;
                tombstones += work.TombstonesTraversed;
            };
            for (int i = 0; i < queries; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var approximate = breadth == HnswIndex.DefaultEfSearch
                    ? index.Search(snapshot, samples[count + i].Vector, 10)
                    : index.Search(snapshot, samples[count + i].Vector, 10, breadth);
                searchTicks += Stopwatch.GetTimestamp() - start;
                var actual = approximate.ToArray();
                actual.Length.ShouldBe(10);
                actual.Select(item => item.EntryReference).Distinct().Count().ShouldBe(10);
                if (deleteHalf) { actual.All(item => item.EntryReference % 2 != 0).ShouldBeTrue(); }
                correct += actual.Intersect(exact[i]).Count();
            }

            double recall = correct / (10.0 * queries);
            _output.WriteLine($"metric={metric} count={count} visible={candidates.Length} dimensions=128 queries={queries} seed={seed} m=16 efConstruction=64 " +
                $"efSearch={breadth} recall@10={recall:F4} visited/query={(double)visited / queries:F2} buildSeconds={build.Elapsed.TotalSeconds:F3} " +
                $"searchMs/query={searchTicks * 1000.0 / Stopwatch.Frequency / queries:F3} tombstonesTraversed={tombstones}");
            if (breadth == HnswIndex.DefaultEfSearch) { defaultRecall = recall; }
            if (count == 512 && breadth == 64) { recall.ShouldBeGreaterThanOrEqualTo(0.95); }
            if (deleteHalf) { tombstones.ShouldBe(0); }
        }
        HnswIndex.DefaultEfSearch.ShouldBe(200);
        defaultRecall.ShouldBeGreaterThanOrEqualTo(0.95);
    }
}
