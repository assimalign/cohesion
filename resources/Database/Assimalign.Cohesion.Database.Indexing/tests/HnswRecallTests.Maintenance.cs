using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using Neighbor = (ulong EntryReference, double Distance);
using Point = (ulong EntryReference, Assimalign.Cohesion.Database.Types.DatabaseVector Vector);

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed partial class HnswRecallTests
{
    private async Task MeasureFiltersAsync(HnswIndex index, TransactionSnapshot snapshot, Point[] candidates, Point[] queries)
    {
        _output.WriteLine("Visits include every upper-layer and base-layer distance evaluation. A new layer charges a new visit.");
        _output.WriteLine("Latch times pool all opening and resumed exploration steps across queries. " +
            "Late drops are counted against all visible output candidates consumed (dropped plus yielded).");
        _output.WriteLine("| Passing | Max visits | ef | Search returned/10 | Search recall@10 | Search visits/query | " +
            "Scan returned/10 | Scan recall@10 | Scan visits/query (upper + base) | Visits / Search visits | Steps/query | Drops/query | " +
            "Dropped/consumed (%) | Latch median (µs) | Latch max (µs) |");
        _output.WriteLine("| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (uint divisor in new uint[] { 2, 10, 100 })
        {
            // The consecutive references make these exactly 50%, 10% and 1% of the corpus.
            var passing = candidates.Where(item => item.EntryReference % divisor == 0).ToArray();
            var exact = new Neighbor[queries.Length][];
            long plainVisits = 0;
            int plainHits = 0, plainCount = 0;
            index.WorkMeasuredForTest = work => plainVisits += work.Visited;
            try
            {
                for (int i = 0; i < queries.Length; i++)
                {
                    exact[i] = (await ExactVectorSearch.FindNearestAsync(VectorMetric.L2, queries[i].Vector, 10,
                        passing.ToAsyncEnumerable(), CancellationToken.None)).ToArray();
                    var plain = index.Search(snapshot, queries[i].Vector, 10, 200).ToArray()
                        .Where(item => item.EntryReference % divisor == 0).ToArray();
                    plainHits += plain.Intersect(exact[i]).Count();
                    plainCount += plain.Length;
                }
            }
            finally { index.WorkMeasuredForTest = null; }

            string plainColumns = $"| {(double)plainCount / queries.Length:F3} | {plainHits / (10.0 * queries.Length):F4} | " +
                $"{(double)plainVisits / queries.Length:F2}";
            await MeasureScanSettingAsync(index, snapshot, queries, exact, divisor, 20_000, (plainColumns, plainVisits, plainHits));
            if (divisor == 100)
            {
                foreach (int cap in new[] { 2_000, 5_000, 10_000 })
                {
                    await MeasureScanSettingAsync(index, snapshot, queries, exact, divisor, cap, (plainColumns, plainVisits, plainHits));
                }
            }
        }
    }

    private async Task MeasureScanSettingAsync(HnswIndex index, TransactionSnapshot snapshot, Point[] queries,
        Neighbor[][] exact, uint divisor, int maxVisits, (string Columns, long Visits, int Hits) plain)
    {
        long upperVisits = 0, baseVisits = 0, steps = 0, drops = 0, yielded = 0;
        int hits = 0, returned = 0;
        var holds = new List<long>();
        index.ScanStepTimedForTest = holds.Add;
        try
        {
            for (int i = 0; i < queries.Length; i++)
            {
                await using var scan = index.OpenScan(snapshot, queries[i].Vector, maxVisits: maxVisits);
                var accepted = new List<Neighbor>(10);
                while (accepted.Count < 10)
                {
                    var batch = await scan.ReadBatchAsync(64, CancellationToken.None);
                    if (batch.IsEmpty) { break; }
                    foreach (var item in batch.Span)
                    {
                        if (item.EntryReference % divisor == 0) { accepted.Add(item); }
                        if (accepted.Count == 10) { break; }
                    }
                }
                hits += accepted.Intersect(exact[i]).Count();
                returned += accepted.Count;
                scan.Visited.ShouldBe(scan.UpperVisited + scan.BaseVisited);
                scan.Visited.ShouldBeLessThanOrEqualTo(maxVisits);
                upperVisits += scan.UpperVisited;
                baseVisits += scan.BaseVisited;
                steps += scan.Steps;
                drops += scan.LateDrops;
                yielded += scan.Yielded;
            }
        }
        finally { index.ScanStepTimedForTest = null; }

        ((long)holds.Count).ShouldBe(steps);
        holds.Count.ShouldBeGreaterThan(0);
        holds.Sort();
        double microsPerTick = 1_000_000.0 / Stopwatch.Frequency;
        double medianMicros = (holds[(holds.Count - 1) / 2] * 0.5 + holds[holds.Count / 2] * 0.5) * microsPerTick;
        long consumed = yielded + drops;
        double queriesRun = queries.Length;
        double recall = hits / (10 * queriesRun);
        _output.WriteLine($"| {100 / divisor}% | {maxVisits} | {HnswIndex.DefaultEfSearch} {plain.Columns} | {returned / queriesRun:F3} | " +
            $"{recall:F4} | {(upperVisits + baseVisits) / queriesRun:F2} " +
            $"({upperVisits / queriesRun:F2} + {baseVisits / queriesRun:F2}) | {(upperVisits + baseVisits) / (double)plain.Visits:F3} | {steps / queriesRun:F2} | {drops / queriesRun:F2} | " +
            $"{drops}/{consumed} ({(consumed == 0 ? 0 : 100.0 * drops / consumed):F2}%) | {medianMicros:F2} | {holds[^1] * microsPerTick:F2} |");

        if (maxVisits == 20_000)
        {
            returned.ShouldBe(10 * queries.Length);
            hits.ShouldBeGreaterThan(plain.Hits);
            if (divisor == 2)
            {
                recall.ShouldBeGreaterThanOrEqualTo(0.95);
                (upperVisits + baseVisits).ShouldBeLessThanOrEqualTo(2 * plain.Visits);
            }
        }
    }

    [HnswLongRecallTheory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: twenty rounds of ten percent churn compared with building the final 50,000 points fresh")]
    [InlineData(50_000, 200)]
    [Trait("Category", "LongRunning")]
    public async Task PruneAsync_TwentyChurnRounds_ShouldMatchFreshRecallAndBoundOwnerPages(int count, int queryCount)
    {
        const int rounds = 20;
        int batchSize = count / 10;
        var (_, samples) = ClusteredVectorData.Create(seed, count + rounds * batchSize + queryCount);
        var live = samples[..count];
        var queries = samples[(samples.Length - queryCount)..];

        int churnPages, peakPages;
        (ulong EntryReference, double Distance)[][] churnResults;
        long churnVisits;
        await using (var harness = new IndexTestHarness())
        {
            harness.Storage.BufferPoolCapacity = 65_536;
            var (_, index) = await HnswTestModel.CreateAsync(harness, 128);
            await InsertPointsAsync(harness, index, PostingTestModel.View(10), live);
            peakPages = harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner);
            for (int round = 0; round < rounds; round++)
            {
                // Interleave deletions across physical pages. Rotate cohorts so all original
                // points disappear by round ten, and every replacement cohort is deleted once.
                var dead = new Point[batchSize];
                var added = samples.AsSpan(count + batchSize * round, batchSize).ToArray();
                for (int i = 0; i < batchSize; i++)
                {
                    int slot = 10 * i + round % 10;
                    dead[i] = live[slot];
                    live[slot] = added[i];
                }
                ulong writer = (ulong)(20 + 2 * round);
                await DeleteAndPruneAsync(harness, index, PostingTestModel.View(writer), dead, count);
                await InsertPointsAsync(harness, index, PostingTestModel.View(writer + 1), added);
                int pages = harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner);
                _output.WriteLine($"round={round + 1} ownerPages={pages}");
                peakPages = Math.Max(peakPages, pages);
            }
            churnPages = harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner);
            (churnResults, churnVisits) = SearchQueries(index, queries);
        }

        // Preserve the relative insertion order of the final survivors in the reference build.
        // The seeded source assigns strictly descending references across the whole sequence.
        Array.Sort(live, (left, right) => right.EntryReference.CompareTo(left.EntryReference));
        await using var fresh = new IndexTestHarness();
        fresh.Storage.BufferPoolCapacity = 65_536;
        var (_, freshIndex) = await HnswTestModel.CreateAsync(fresh, 128);
        await InsertPointsAsync(fresh, freshIndex, PostingTestModel.View(10), live);
        int freshPages = fresh.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner);
        var (freshResults, freshVisits) = SearchQueries(freshIndex, queries);

        int freshHits = 0, churnHits = 0;
        for (int q = 0; q < queryCount; q++)
        {
            var exact = (await ExactVectorSearch.FindNearestAsync(VectorMetric.L2, queries[q].Vector, 10,
                live.ToAsyncEnumerable(), CancellationToken.None)).ToArray();
            churnHits += churnResults[q].Intersect(exact).Count();
            freshHits += freshResults[q].Intersect(exact).Count();
        }
        double denominator = 10.0 * queryCount;
        _output.WriteLine($"rounds={rounds} replaced/round={batchSize} efSearch=200 " +
            $"churnRecall={churnHits / denominator:F4} churnVisits/query={(double)churnVisits / queryCount:F2} churnPages={churnPages} peakPages={peakPages} " +
            $"freshRecall={freshHits / denominator:F4} freshVisits/query={(double)freshVisits / queryCount:F2} freshPages={freshPages}");
        Math.Abs(churnHits - freshHits).ShouldBeLessThanOrEqualTo((int)(0.02 * denominator));
        peakPages.ShouldBeLessThanOrEqualTo((int)(1.5 * freshPages));
    }

    private static ((ulong EntryReference, double Distance)[][] Results, long Visits) SearchQueries(HnswIndex index, Point[] queries)
    {
        var results = new (ulong EntryReference, double Distance)[queries.Length][];
        long visits = 0;
        index.WorkMeasuredForTest = work =>
        {
            visits += work.Visited;
            work.TombstonesTraversed.ShouldBe(0);
        };
        var snapshot = PostingTestModel.View();
        for (int q = 0; q < queries.Length; q++)
        {
            results[q] = index.Search(snapshot, queries[q].Vector, 10, 200).ToArray();
            results[q].Length.ShouldBe(10);
        }
        return (results, visits);
    }

    private static async Task DeleteAndPruneAsync(IndexTestHarness harness, HnswIndex index, TransactionSnapshot snapshot,
        Point[] dead, int count)
    {
        foreach (var chunk in dead.Chunk(IndexBuildLoop.ChunkSize))
        {
            using var bracket = harness.Storage.BeginTransaction();
            foreach (var point in chunk)
            {
                await index.DeleteAsync(bracket, snapshot, point.EntryReference, CancellationToken.None);
            }
            bracket.Commit();
            CheckpointIfDue(harness);
        }

        long removed = 0;
        int maxCalls = 12 * count / BTreeIndexManager.PrunePageBudget + 10;
        for (int pass = 0; pass < maxCalls && removed < dead.Length; pass++)
        {
            removed += await harness.IndexManager.PruneAsync(new(snapshot.Owner.Value + 1), CancellationToken.None);
            CheckpointIfDue(harness);
        }
        removed.ShouldBe(dead.LongLength);
    }

    private static async Task InsertPointsAsync(IndexTestHarness harness, HnswIndex index, TransactionSnapshot snapshot,
        Point[] candidates)
    {
        await IndexBuildLoop.RunAsync(candidates, async (chunk, token) =>
        {
            using var bracket = harness.Storage.BeginTransaction();
            foreach (var candidate in chunk)
            {
                await index.InsertAsync(bracket, snapshot, candidate.EntryReference, candidate.Vector, token);
            }
            bracket.Commit();
            CheckpointIfDue(harness);
        }, _ => default, CancellationToken.None);
    }

    private static void CheckpointIfDue(IndexTestHarness harness)
    {
        if (harness.Storage.JournalBytesSinceCheckpoint > 64L * 1024 * 1024) { harness.Storage.Checkpoint(); }
    }
}
