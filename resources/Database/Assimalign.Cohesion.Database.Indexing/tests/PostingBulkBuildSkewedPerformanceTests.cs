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
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingBulkBuildSkewedPerformanceTests
{
    private const int Documents = 100_000;
    private const int Vocabulary = 1_024;
    private const int Seed = 1626;
    private readonly ITestOutputHelper _output;

    public PostingBulkBuildSkewedPerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [PostingQueryLongFact(DisplayName = "Cohesion Test [Database.Indexing] - BulkBuild: compare two builds and five query shapes over 100,000 skewed text documents")]
    public async Task BulkBuild_SkewedTextCorpus_ShouldMatchInsertsAcrossFiveMeasuredQueries()
    {
        // Arrange
        var corpus = MakeCorpus();
        await using var bulkStorage = new IndexTestHarness();
        await using var insertStorage = new IndexTestHarness();
        string[] expressions = ["w0000", "w0000 & w1000", "w0000 <-> w0001", "w010:*", "w0007"];
        var reader = PostingTestModel.View(20);

        // Act
        var bulk = await MeasureBuildAsync(bulkStorage, corpus, bulk: true);
        var inserted = await MeasureBuildAsync(insertStorage, corpus, bulk: false);
        _output.WriteLine($"Seed {Seed}, {Documents} documents, {Vocabulary} terms, Zipf(1.2), " +
            $"{corpus.Documents.Sum(row => row.Length)} postings. " +
            $"Sorted bulk build {bulk.Seconds:F3} s, {bulk.Pages} pages. Document inserts {inserted.Seconds:F3} s, {inserted.Pages} pages.");

        var bulkHits = new (ulong, float, bool)[Documents];
        var insertHits = new (ulong, float, bool)[Documents];
        for (int shape = 0; shape < expressions.Length; shape++)
        {
            var query = TextQuery.ParseLiteral(expressions[shape]);
            int k = shape == 4 ? 10 : 0;
            int repetitions = shape == 1 ? 32 : 1;
            double[] bulkTimes = new double[6], insertTimes = new double[6];
            // Two warm pairs then six timed pairs. Each tree leads half the pairs.
            for (int sample = -2; sample < bulkTimes.Length; sample++)
            {
                bool bulkFirst = sample % 2 == 0;
                var first = await SampleAsync(bulkFirst ? bulk.Index : inserted.Index, bulkFirst ? bulkHits : insertHits);
                var second = await SampleAsync(bulkFirst ? inserted.Index : bulk.Index, bulkFirst ? insertHits : bulkHits);
                first.Count.ShouldBe(corpus.Expected[shape]);
                second.Count.ShouldBe(first.Count);
                bulkHits.AsSpan(0, first.Count).SequenceEqual(insertHits.AsSpan(0, first.Count)).ShouldBeTrue();
                if (sample >= 0)
                {
                    bulkTimes[sample] = bulkFirst ? first.Milliseconds : second.Milliseconds;
                    insertTimes[sample] = bulkFirst ? second.Milliseconds : first.Milliseconds;
                }
            }
            Array.Sort(bulkTimes);
            Array.Sort(insertTimes);
            _output.WriteLine($"{expressions[shape]}, k={k}, {corpus.Expected[shape]} results, " +
                $"sorted bulk median {(bulkTimes[2] + bulkTimes[3]) / 2:F3} ms, " +
                $"document inserts median {(insertTimes[2] + insertTimes[3]) / 2:F3} ms.");

            async Task<(int Count, double Milliseconds)> SampleAsync(PostingIndex index, (ulong, float, bool)[] hits)
            {
                // Group the sub-millisecond AND measurements to reduce scheduler and timer noise.
                int count = 0;
                double total = 0;
                for (int repeat = 0; repeat < repetitions; repeat++)
                {
                    var run = await ReadAsync(index, reader, query, k, hits);
                    count = run.Count;
                    total += run.Milliseconds;
                }
                return (count, total / repetitions);
            }
        }
        var sparse = TextQuery.ParseLiteral(expressions[1]);
        await ReportSparseSeekWorkAsync("Sorted bulk", bulk.Index, reader, sparse, corpus.Expected[1]);
        await ReportSparseSeekWorkAsync("Document inserts", inserted.Index, reader, sparse, corpus.Expected[1]);

        // Assert
        bulk.Pages.ShouldBeLessThanOrEqualTo(inserted.Pages);
    }

    // Instrument a separate complete scan so counting and tracking first visits cannot affect the timed samples.
    private async Task ReportSparseSeekWorkAsync(string label, PostingIndex index, TransactionSnapshot reader,
        TextQuery query, int expected)
    {
        var pages = new HashSet<long>();
        int batches = 0, maxSlab = 0, maxSkipped = 0, hits = 0;
        long prefix = 0, firstVisitPrefix = 0, total = 0;
        index.BatchDecodedForTest = (page, count, decoded, skipped) =>
        {
            batches++;
            maxSlab = Math.Max(maxSlab, count);
            maxSkipped = Math.Max(maxSkipped, skipped);
            total += decoded;
            prefix += skipped;
            if (pages.Add(page)) { firstVisitPrefix += skipped; }
        };
        try
        {
            await using var scan = index.OpenScan(reader, query, visitLimit: 100_000_000, memoryLimitBytes: 128 * 1024 * 1024);
            while (await scan.MoveNextAsync()) { hits++; }
            scan.StoppedAtBound.ShouldBeFalse();
            hits.ShouldBe(expected);
        }
        finally { index.BatchDecodedForTest = null; }
        _output.WriteLine($"{label} w0000 & w1000 work, {batches} batches over {pages.Count} distinct pages, " +
            $"{total} records decoded, {prefix} before the seek target ({firstVisitPrefix} on a first page visit), " +
            $"largest slab {maxSlab} records, largest skipped prefix {maxSkipped} records.");
    }

    private sealed record Corpus(PostingTerm[][] Documents, (ulong Reference, int Length)[] Markers,
        List<(IndexKey Term, ulong Reference, ReadOnlyMemory<byte> Payload)>[] ByTerm, int[] Expected);

    private static Corpus MakeCorpus()
    {
        var random = new Random(Seed);
        var cumulative = new double[Vocabulary];
        var byTerm = new List<(IndexKey, ulong, ReadOnlyMemory<byte>)>[Vocabulary];
        double mass = 0;
        for (int rank = 0; rank < Vocabulary; rank++)
        {
            mass += 1 / Math.Pow(rank + 1, 1.2);
            cumulative[rank] = mass;
            byTerm[rank] = [];
        }
        var encoded = new Dictionary<(int Rank, int Mask), PostingTerm>();
        var documents = new PostingTerm[Documents][];
        var markers = new (ulong, int)[Documents];
        var expected = new int[5];
        for (int id = 0; id < Documents; id++)
        {
            var tokens = new int[random.Next(4, 9)];
            for (int position = 0; position < tokens.Length; position++)
            {
                int slot = Array.BinarySearch(cumulative, random.NextDouble() * mass);
                tokens[position] = slot < 0 ? ~slot : slot;
            }
            if (tokens.Contains(0)) { expected[0]++; }
            if (tokens.Contains(0) && tokens.Contains(1000)) { expected[1]++; }
            if (Enumerable.Range(1, tokens.Length - 1).Any(i => tokens[i - 1] == 0 && tokens[i] == 1)) { expected[2]++; }
            if (tokens.Any(rank => rank is >= 100 and <= 109)) { expected[3]++; }
            if (tokens.Contains(7)) { expected[4]++; }

            markers[id] = ((ulong)id, tokens.Length);
            documents[id] = tokens.Distinct().Order().Select(rank =>
            {
                int mask = 0;
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (tokens[i] == rank) { mask |= 1 << i; }
                }
                if (!encoded.TryGetValue((rank, mask), out var term))
                {
                    string spelling = "w" + rank.ToString("D4", CultureInfo.InvariantCulture);
                    var positions = Enumerable.Range(0, tokens.Length).Where(i => (mask & (1 << i)) != 0)
                        .Select(i => TextPosition.Create(i + 1, (TextWeight)(i % 4)));
                    term = PostingTerm.Encode(TextLexeme.Create(spelling, positions));
                    encoded.Add((rank, mask), term);
                }
                byTerm[rank].Add((term.Term, (ulong)id, term.Payload));
                return term;
            }).ToArray();
        }
        expected[4] = Math.Min(expected[4], 10);
        return new(documents, markers, byTerm, expected);
    }

    private static async Task<(PostingIndex Index, double Seconds, int Pages)> MeasureBuildAsync(IndexTestHarness harness,
        Corpus corpus, bool bulk)
    {
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        const int checkpointInterval = 8192;
        int consumed = 0, nextCheckpoint = checkpointInterval;
        long start = Stopwatch.GetTimestamp();
        if (bulk)
        {
            foreach (int count in index.BulkBuild(writer, corpus.Markers, corpus.ByTerm.SelectMany(bucket => bucket)))
            {
                CheckpointAfter(count);
            }
        }
        else
        {
            for (int first = 0; first < Documents; first += 64)
            {
                using var bracket = harness.Storage.BeginTransaction();
                int count = 0;
                for (int id = first; id < Math.Min(first + 64, Documents); id++)
                {
                    await index.InsertAsync(bracket, writer, (ulong)id, corpus.Markers[id].Length, corpus.Documents[id]);
                    count += 1 + corpus.Documents[id].Length;
                }
                bracket.Commit();
                CheckpointAfter(count);
            }
        }
        harness.Storage.Checkpoint();
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        return (index, seconds, harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner));

        void CheckpointAfter(int count)
        {
            consumed += count;
            if (consumed >= nextCheckpoint)
            {
                harness.Storage.Checkpoint();
                nextCheckpoint += checkpointInterval;
            }
        }
    }

    private static async Task<(int Count, double Milliseconds)> ReadAsync(PostingIndex index, TransactionSnapshot reader,
        TextQuery query, int k, (ulong, float, bool)[] hits)
    {
        const int visitLimit = 100_000_000, memoryLimit = 128 * 1024 * 1024;
        long start = Stopwatch.GetTimestamp();
        int count = 0;
        bool stopped;
        if (k == 0)
        {
            await using var scan = index.OpenScan(reader, query, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
            while (await scan.MoveNextAsync())
            {
                hits[count++] = (scan.CurrentEntryReference, 0, scan.RequiresRecheck);
            }
            stopped = scan.StoppedAtBound;
        }
        else
        {
            var ranked = index.FindTopK(reader, query, k, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
            ranked.Matches.CopyTo(hits, 0);
            count = ranked.Matches.Length;
            stopped = ranked.StoppedAtBound;
        }
        double milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        stopped.ShouldBeFalse();
        return (count, milliseconds);
    }
}
