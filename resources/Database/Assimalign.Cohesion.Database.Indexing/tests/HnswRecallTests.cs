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
    [InlineData(VectorMetric.L2, "9584B7695179EFCEAB9F92F0BAA19DE71FC81D52BE7D34052FBA83695281C56A")]
    [InlineData(VectorMetric.Cosine, "3D52F8A4ADC25452CDD1504E45B2BDC186860D6202D06799B4D506A9EF0ADBA9")]
    [InlineData(VectorMetric.InnerProduct, "036EBC8CAAA73A2DCE04883E9DB86A35C62577EA1D5DA6DA93D9C50D646F4503")]
    [InlineData(VectorMetric.L1, "BFB858D51DAE87AC5D57AAD38312D331394A3DE7B92613815F1D289C02B6AB63")]
    public Task Search_ClusteredPoints_ShouldRecoverExactNeighbors(VectorMetric metric, string expectedPageHash)
        => MeasureAsync(metric, count: 512, queries: 32, deleteHalf: false, expectedPageHash);

    [HnswLongRecallTheory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: recall at ten on 50,000 clustered 128D points")]
    [InlineData(VectorMetric.L2, "3D85845A58E808C0E79CA0E0C5A1F8232F21E329C7632F64267C5EFB2DDB25C1")]
    [InlineData(VectorMetric.Cosine, "7AC34A6CA87680092E60A083FCD75FE1A677189062AE9A6842A0E207F50991AE")]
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

        var exact = new (ulong EntryReference, double Distance)[queries][];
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
