using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingQueryPerformanceTests
{
    private const int documents = 200_000;
    private const int vocabulary = 128;
    private const int positions = 4;
    private const int seed = 1626;
    private readonly ITestOutputHelper _output;

    public PostingQueryPerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [PostingQueryLongFact(DisplayName = "Cohesion Test [Database.Indexing] - OpenScan: measure five queries over 200,000 Zipf-distributed documents")]
    public async Task OpenScan_ZipfCorpus_ShouldCompleteFiveMeasuredQueries()
    {
        // Each document has four token positions sampled independently from Zipf(1).
        // Precompute the 15 nonempty incidence masks per lexeme using the writer codec.
        var ranks = new int[positions];
        var distribution = new double[vocabulary];
        var termsByMask = new PostingTerm[vocabulary, 1 << positions];
        double mass = 0;
        for (int rank = 0; rank < vocabulary; rank++)
        {
            mass += 1d / (rank + 1);
            distribution[rank] = mass;
            string text = "q" + rank.ToString("D3", CultureInfo.InvariantCulture);
            for (int mask = 1; mask < 1 << positions; mask++)
            {
                var values = Enumerable.Range(0, positions).Where(i => (mask & (1 << i)) != 0)
                    .Select(i => TextPosition.Create(i + 1, (TextWeight)i));
                termsByMask[rank, mask] = PostingTerm.Encode(TextLexeme.Create(text, values));
            }
        }
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(10);
        var reader = PostingTestModel.View(20);
        int[] expected = new int[5];
        var random = new Random(seed);
        for (int first = 0; first < documents; first += 64)
        {
            using var bracket = harness.Storage.BeginTransaction();
            for (int id = first; id < Math.Min(first + 64, documents); id++)
            {
                for (int i = 0; i < ranks.Length; i++)
                {
                    int slot = Array.BinarySearch(distribution, random.NextDouble() * mass);
                    ranks[i] = slot < 0 ? ~slot : slot;
                }
                if (ranks.Contains(0)) { expected[0]++; }
                if (ranks.Contains(0) && ranks.Contains(1) && ranks.Contains(2)) { expected[1]++; }
                if ((ranks[0] == 0 && ranks[1] == 1) || (ranks[1] == 0 && ranks[2] == 1)
                    || (ranks[2] == 0 && ranks[3] == 1)) { expected[2]++; }
                if (ranks.Any(rank => rank is >= 10 and < 20)) { expected[3]++; }
                if (ranks.Contains(7)) { expected[4]++; }
                var terms = ranks.Distinct().Order().Select(rank =>
                {
                    int mask = 0;
                    for (int i = 0; i < ranks.Length; i++)
                    {
                        if (ranks[i] == rank) { mask |= 1 << i; }
                    }
                    return termsByMask[rank, mask];
                }).ToArray();
                await index.InsertAsync(bracket, writer, (ulong)id, positions, terms);
            }
            bracket.Commit();
            if (first % 2048 == 0) { harness.Storage.Checkpoint(); }
        }
        expected[4] = Math.Min(expected[4], 10);
        harness.Storage.Checkpoint();
        int pages = harness.Storage.GetOwnerIndexPageCount(PostingTestModel.Owner);
        _output.WriteLine($"Architecture {RuntimeInformation.ProcessArchitecture}, seed {seed}, {documents} documents, {vocabulary} terms, {pages} owner pages, {(long)pages * Page.Size} bytes.");

        string[] queries = ["q000", "q000 & q001 & q002", "q000 <-> q001", "q01:*", "q007"];
        for (int shape = 0; shape < queries.Length; shape++)
        {
            var query = TextQuery.ParseLiteral(queries[shape]);
            int k = shape == 4 ? 10 : 0;
            (await EvaluateAsync(query, k)).ShouldBe(expected[shape]);
            // One warmup, seven measured full enumerations. Install the latch timing
            // observer only on the separate measurement following the latency samples.
            double[] milliseconds = new double[7];
            for (int sample = 0; sample < milliseconds.Length; sample++)
            {
                long start = Stopwatch.GetTimestamp();
                int count = await EvaluateAsync(query, k);
                milliseconds[sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                count.ShouldBe(expected[shape]);
            }
            Array.Sort(milliseconds);
            long longest = 0;
            index.QueryReadTimedForTest = ticks => longest = Math.Max(longest, ticks);
            try { (await EvaluateAsync(query, k)).ShouldBe(expected[shape]); }
            finally { index.QueryReadTimedForTest = null; }
            longest.ShouldBeGreaterThan(0);
            _output.WriteLine($"{queries[shape]}, k={k}, results {expected[shape]}, median {milliseconds[3]:F3} ms, worst {milliseconds[^1]:F3} ms, longest read latch {Stopwatch.GetElapsedTime(0, longest).TotalMilliseconds:F4} ms.");
        }

        async Task<int> EvaluateAsync(TextQuery query, int k)
        {
            const int visitLimit = 100_000_000;
            const int memoryLimit = 128 * 1024 * 1024;
            if (k != 0)
            {
                var ranked = index.FindTopK(reader, query, k, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
                ranked.StoppedAtBound.ShouldBeFalse();
                return ranked.Matches.Length;
            }
            await using var scan = index.OpenScan(reader, query, visitLimit: visitLimit, memoryLimitBytes: memoryLimit);
            int count = 0;
            while (await scan.MoveNextAsync()) { count++; }
            scan.StoppedAtBound.ShouldBeFalse();
            return count;
        }
    }
}
