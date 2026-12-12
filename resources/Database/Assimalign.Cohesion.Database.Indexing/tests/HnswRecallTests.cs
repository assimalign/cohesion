using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class HnswRecallTests
{
    private const int seed = 1627;
    private readonly ITestOutputHelper _output;

    public HnswRecallTests(ITestOutputHelper output) { _output = output; }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: held-out clustered queries agree with exact nearest neighbors")]
    [InlineData(VectorMetric.L2, "279E41428BA011D6183D8905EC257B05DE666381AE1D7079EADC573E8B1F514E")]
    [InlineData(VectorMetric.Cosine, "6C794CF42B3215F03DC1DA316C6537DB9D495947D9D462C8D0105431FF5ACB1F")]
    [InlineData(VectorMetric.InnerProduct, "4A28BD38F77B0EDA1A9D5BCB0B15A17255B022929B9B7472C6AD6A09E22603C0")]
    [InlineData(VectorMetric.L1, "7DC37B48F5B9964970873EF7A30C1D7F0FEA10B4B3FAE9FFFC5C3A1DF33CD4B9")]
    public Task Search_ClusteredPoints_ShouldRecoverExactNeighbors(VectorMetric metric, string expectedPageHash)
        => MeasureAsync(metric, count: 512, queries: 32, deleteHalf: false, expectedPageHash);

    [HnswLongRecallTheory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: recall at ten on 50,000 clustered 128D points")]
    [InlineData(VectorMetric.L2, "7591003306F0FCC6682AE5DF0C49256EEEB41725643A211628BE84895C70E23B")]
    [InlineData(VectorMetric.Cosine, "05687070935073BF453A9DE3F82E2BA07D96E77E3740C2FEEEFCE8134C67F75A")]
    [Trait("Category", "LongRunning")]
    public Task Search_LargeClusteredGraph_ShouldReachTargetRecall(VectorMetric metric, string expectedPageHash)
        => MeasureAsync(metric, count: 50_000, queries: 200, deleteHalf: false, expectedPageHash);

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: traversal crosses tombstones after half the points are purged")]
    public Task Search_HalfDeletedGraph_ShouldFindOnlySurvivingNeighbors()
        => MeasureAsync(VectorMetric.L2, count: 512, queries: 32, deleteHalf: true);

    private async Task MeasureAsync(VectorMetric metric, int count, int queries, bool deleteHalf, string? expectedPageHash = null)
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
        await IndexBuildLoop.RunAsync(candidates, async (chunk, token) =>
        {
            using var bracket = harness.Storage.BeginTransaction();
            foreach (var candidate in chunk)
            {
                await index.InsertAsync(bracket, snapshot, candidate.EntryReference, candidate.Vector, token);
            }
            bracket.Commit();
            if (harness.Storage.JournalBytesSinceCheckpoint > 64L * 1024 * 1024) { harness.Storage.Checkpoint(); }
        }, _ => default, CancellationToken.None);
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
        if (deleteHalf)
        {
            using var deletion = harness.Storage.BeginTransaction();
            snapshot = PostingTestModel.View(20);
            foreach (var candidate in candidates.Where(item => item.EntryReference % 2 == 0))
            {
                await index.DeleteAsync(deletion, snapshot, candidate.EntryReference);
            }
            deletion.Commit();
            long removed = 0;
            for (int covered = 0; covered < count; covered += BTreeIndexManager.PrunePageBudget)
            {
                removed += await harness.IndexManager.PruneAsync(new(21));
            }
            removed.ShouldBe(count / 2L);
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
            if (deleteHalf) { tombstones.ShouldBeGreaterThan(0); }
        }
        HnswIndex.DefaultEfSearch.ShouldBe(200);
        defaultRecall.ShouldBeGreaterThanOrEqualTo(0.95);
    }
}
