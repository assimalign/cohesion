using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingSizeTests
{
    private const int documents = 100_000;
    private const int vocabulary = 128;
    private const int positions = 4;
    private const int seed = 1626;
    private readonly ITestOutputHelper _output;

    public PostingSizeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Postings: frozen Zipf corpus uses fewer owner pages and bounds cursor allocations (#1626)")]
    public async Task OpenCursor_FrozenZipfCorpus_ShouldBoundPagesAndShortScanAllocations()
    {
        // Arrange: both owners receive identical term bytes, references and position/weight
        // payloads. Each document samples four positions independently from a finite Zipf(1).
        await using var harness = new IndexTestHarness();
        var manager = PostingIndexManager.Create(harness.IndexManager);
        var setup = await harness.BeginAsync();
        var index = await manager.CreateIndexAsync(setup, 1, "terms");
        var btree = await harness.IndexManager.CreateIndexAsync(setup, 2, new IndexDefinition("pairs"));
        await harness.CommitAsync(setup);
        var writer = new TransactionSnapshot(new(10), default, new(11), []);
        var reader = new TransactionSnapshot(new(20), default, new(21), []);
        var random = new Random(seed);
        var keys = new IndexKey[vocabulary];
        var distribution = new double[vocabulary];
        double mass = 0;
        for (int rank = 0; rank < vocabulary; rank++)
        {
            keys[rank] = new(Encoding.UTF8.GetBytes("term" + rank.ToString("D3", CultureInfo.InvariantCulture)));
            mass += 1d / (rank + 1);
            distribution[rank] = mass;
        }
        var expectedCounts = new long[vocabulary];
        long postingCount = 0;
        for (int first = 0; first < documents; first += 64)
        {
            using var bracket = harness.Storage.BeginTransaction();
            for (int document = first; document < Math.Min(first + 64, documents); document++)
            {
                var terms = GenerateTerms(random, keys, distribution, expectedCounts);
                await index.InsertAsync(bracket, writer, (ulong)document, positions, terms, CancellationToken.None);
                foreach (var term in terms)
                {
                    await btree.InsertVersionAsync(bracket, term.Term, (ulong)document, writer.Owner, default, term.Payload);
                }
                postingCount += terms.Length;
            }
            bracket.Commit();
            if (first % 2048 == 0) { harness.Storage.Checkpoint(); }
        }

        // Act: count all the owner's pages after an entire clean pass. Empty space retained
        // by existing splits, counters and the hidden per-document list all count in the result.
        long previous = index.CompletedPrunePasses;
        int passLimit = harness.Storage.GetOwnerIndexPageCount(1) + harness.Storage.GetOwnerIndexPageCount(2) + vocabulary + 1;
        for (int call = 0; index.CompletedPrunePasses == previous && call < passLimit; call++)
        { await harness.IndexManager.PruneAsync(new(20), CancellationToken.None); }
        index.CompletedPrunePasses.ShouldBeGreaterThan(previous);
        harness.Storage.Checkpoint();
        int postingPages = harness.Storage.GetOwnerIndexPageCount(1);
        int btreePages = harness.Storage.GetOwnerIndexPageCount(2);
        double postingBytes = (long)postingPages * Page.Size / (double)postingCount;
        double btreeBytes = (long)btreePages * Page.Size / (double)postingCount;
        const int rareRank = vocabulary - 1;
        long hotAllocation = MeasureShortScan(index, reader, keys[0]);
        long rareAllocation = MeasureShortScan(index, reader, keys[rareRank]);

        // Assert: both the persisted term counts and root totals agree with the generator.
        for (int rank = 0; rank < vocabulary; rank++)
        {
            var counters = index.GetCounters(keys[rank]);
            counters.PostingCount.ShouldBe(expectedCounts[rank]);
            counters.EntryCount.ShouldBe((long)documents);
            counters.TotalDocumentLength.ShouldBe((long)documents * positions);
        }
        _output.WriteLine($"Zipf(1), seed {seed}, vocabulary {vocabulary}, entries {documents}, postings {postingCount}.");
        _output.WriteLine($"Posting owner: {postingPages} pages, {postingBytes:F3} bytes/posting. B-tree owner: {btreePages} pages, {btreeBytes:F3} bytes/posting. Factor = {btreeBytes / postingBytes:F3}.");
        _output.WriteLine($"Ten-result cursor allocation: {expectedCounts[0]}-posting list {hotAllocation} bytes, {expectedCounts[rareRank]}-posting list {rareAllocation} bytes.");
        postingPages.ShouldBeLessThan(btreePages);
        expectedCounts[0].ShouldBeGreaterThan(20 * expectedCounts[rareRank]);
        hotAllocation.ShouldBeLessThan(40 * 1024);
        hotAllocation.ShouldBeLessThanOrEqualTo(rareAllocation + 1024);
    }

    private static PostingTerm[] GenerateTerms(Random random, IndexKey[] keys, double[] distribution, long[] counts)
    {
        var occurrences = new SortedDictionary<int, List<ushort>>();
        for (int position = 1; position <= positions; position++)
        {
            int rank = Array.BinarySearch(distribution, random.NextDouble() * distribution[^1]);
            if (rank < 0) { rank = ~rank; }
            if (!occurrences.TryGetValue(rank, out var values))
            {
                values = [];
                occurrences.Add(rank, values);
            }
            values.Add((ushort)(position | ((position - 1) << 14)));
        }
        var terms = new PostingTerm[occurrences.Count];
        int term = 0;
        foreach (var (rank, values) in occurrences)
        {
            counts[rank]++;
            var bytes = new byte[sizeof(ushort) * values.Count];
            for (int i = 0; i < values.Count; i++)
            { BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * sizeof(ushort)), values[i]); }
            terms[term++] = new(keys[rank], bytes);
        }
        return terms;
    }

    private static long MeasureShortScan(PostingIndex index, TransactionSnapshot reader, IndexKey key)
    {
        long best = long.MaxValue;
        for (int round = 0; round < 4; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var cursor = index.OpenCursor(reader, key);
            int moved = 0;
            ulong last = 0;
            try
            {
                while (moved < 10 && cursor.MoveNextAsync(CancellationToken.None).GetAwaiter().GetResult())
                {
                    if (cursor.CurrentPayload.IsEmpty || (moved > 0 && cursor.CurrentEntryReference <= last)) { break; }
                    last = cursor.CurrentEntryReference;
                    moved++;
                }
            }
            finally { cursor.DisposeAsync().GetAwaiter().GetResult(); }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            moved.ShouldBe(10);
            if (round > 0) { best = Math.Min(best, bytes); }
        }
        return best;
    }
}
