using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingBulkBuildPerformanceTests
{
    private const int Documents = 200_000;
    private const int Vocabulary = 16;
    private const int CheckpointInterval = 2048;
    private readonly ITestOutputHelper _output;

    public PostingBulkBuildPerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [PostingQueryLongFact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: compare page count, build time and query time over 200,000 documents")]
    public async Task BulkBuild_ComparedWithDocumentInserts_ShouldUseAtMostAsManyPages()
    {
        // Arrange
        // Each document has one weighted occurrence of q00..q15. Both source orders can
        // be generated directly. Neither timed build includes a caller-side sort.
        var terms = Enumerable.Range(0, Vocabulary).Select(rank => new[]
        {
            PostingTerm.Encode(TextLexeme.Create("q" + rank.ToString("D2", CultureInfo.InvariantCulture),
                [TextPosition.Create(1, TextWeight.A)]))
        }).ToArray();
        await using var bulkStorage = new IndexTestHarness();
        await using var insertStorage = new IndexTestHarness();
        var query = TextQuery.ParseLiteral("q03 | q07");
        var reader = PostingTestModel.View(20);

        // Act
        var bulk = await MeasureBuildAsync(bulkStorage, terms, bulk: true);
        var inserted = await MeasureBuildAsync(insertStorage, terms, bulk: false);
        // Keep both trees open. Warm both for four pairs, then alternate which tree
        // runs first across six measured pairs on the same query and snapshot.
        double[] bulkTimes = new double[6];
        double[] insertTimes = new double[6];
        for (int sample = -4; sample < bulkTimes.Length; sample++)
        {
            bool bulkFirst = sample % 2 == 0;
            double first = await QueryAsync(bulkFirst ? bulk.Index : inserted.Index);
            double second = await QueryAsync(bulkFirst ? inserted.Index : bulk.Index);
            if (sample >= 0)
            {
                bulkTimes[sample] = bulkFirst ? first : second;
                insertTimes[sample] = bulkFirst ? second : first;
            }
        }
        Report("Sorted bulk", bulk.Seconds, bulk.Pages, bulkTimes);
        Report("Document inserts", inserted.Seconds, inserted.Pages, insertTimes);
        await MeasureWorkAsync("Sorted bulk", bulk.Index);
        await MeasureWorkAsync("Document inserts", inserted.Index);

        // Assert
        bulk.Pages.ShouldBeLessThanOrEqualTo(inserted.Pages);

        async Task<double> QueryAsync(PostingIndex index)
        {
            long start = Stopwatch.GetTimestamp();
            await using var scan = index.OpenScan(reader, query);
            int hits = 0;
            ulong referenceSum = 0;
            while (await scan.MoveNextAsync())
            {
                hits++;
                referenceSum += scan.CurrentEntryReference;
            }
            double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            scan.StoppedAtBound.ShouldBeFalse();
            hits.ShouldBe(2 * Documents / Vocabulary);
            ulong groups = Documents / Vocabulary;
            referenceSum.ShouldBe(groups * (3 + 7) + Vocabulary * groups * (groups - 1));
            return milliseconds;
        }

        void Report(string label, double seconds, int pages, double[] samples)
        {
            Array.Sort(samples);
            double median = (samples[2] + samples[3]) / 2;
            _output.WriteLine($"{label}, {Documents} documents and postings, build {seconds:F3} s, " +
                $"{pages} owner pages, q03 | q07 median {median:F3} ms.");
        }

        // One additional, untimed scan per index. A prefix record was decoded before the
        // requested continuation and supplied no candidate for the visibility test.
        async Task MeasureWorkAsync(string label, PostingIndex index)
        {
            int pins = 0, branches = 0, comparisons = 0, batches = 0, maxLeafCount = 0;
            long decoded = 0, prefix = 0;
            var leaves = new HashSet<long>();
            index.PageVisitedForTest = () => pins++;
            index.BranchSearchedForTest = count => { branches++; comparisons += count; };
            index.BatchDecodedForTest = (page, leafCount, records, skipped) =>
            {
                batches++;
                leaves.Add(page);
                maxLeafCount = Math.Max(maxLeafCount, leafCount);
                decoded += records;
                prefix += skipped;
            };
            try { await QueryAsync(index); }
            finally
            {
                index.PageVisitedForTest = null;
                index.BranchSearchedForTest = null;
                index.BatchDecodedForTest = null;
            }
            (decoded - prefix).ShouldBe(2L * Documents / Vocabulary);
            _output.WriteLine($"{label} q03 | q07 work: {pins} posting page pins, {branches} branches searched, " +
                $"{comparisons} child-maximum comparisons, {batches} batches over {leaves.Count} distinct slabs, " +
                $"largest slab {maxLeafCount} records, {decoded} records decoded including {prefix} before the continuation.");
        }
    }

    private static async Task<(PostingIndex Index, double Seconds, int Pages)> MeasureBuildAsync(
        IndexTestHarness harness, PostingTerm[][] terms, bool bulk)
    {
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        long start = Stopwatch.GetTimestamp();
        if (bulk)
        {
            // Markers and postings account for two input items per document.
            int records = 0;
            foreach (int batch in index.BulkBuild(writer, DocumentsByReference(), PostingsByTerm(terms)))
            {
                records += batch;
                if (records % (2 * CheckpointInterval) < batch) { harness.Storage.Checkpoint(); }
            }
            records.ShouldBe(2 * Documents);
        }
        else
        {
            for (int first = 0; first < Documents; first += 64)
            {
                using var bracket = harness.Storage.BeginTransaction();
                for (int id = first; id < Math.Min(first + 64, Documents); id++)
                {
                    await index.InsertAsync(bracket, writer, (ulong)id, 1, terms[id % Vocabulary]);
                }
                bracket.Commit();
                if ((first + 64) % CheckpointInterval == 0) { harness.Storage.Checkpoint(); }
            }
        }
        harness.Storage.Checkpoint();
        double buildSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        int pages = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        return (index, buildSeconds, pages);
    }

    private static IEnumerable<(ulong, int)> DocumentsByReference()
    {
        for (int id = 0; id < Documents; id++) { yield return ((ulong)id, 1); }
    }

    private static IEnumerable<(IndexKey, ulong, ReadOnlyMemory<byte>)> PostingsByTerm(PostingTerm[][] terms)
    {
        for (int rank = 0; rank < Vocabulary; rank++)
        {
            var term = terms[rank][0];
            for (int id = rank; id < Documents; id += Vocabulary)
            {
                yield return (term.Term, (ulong)id, term.Payload);
            }
        }
    }
}
