using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class IndexEntryRunTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should fill a tree like inserts in arrival order")]
    [InlineData(1, 3_000, 16 * 1024, 20)]
    [InlineData(2, 3_000, 64 * 1024, 5)]
    [InlineData(3, 3_000, 16 * 1024 * 1024, 1)]
    [InlineData(4, 400, 5 * 1024, 8)]
    [InlineData(5, 3_000, 200_000, 2)]
    public async Task InsertAsync_RandomEntries_ShouldFillTreeLikeArrivalOrder(int seed, int count, long limit, int leastRuns)
    {
        // Arrange
        var random = new Random(seed);
        var entries = Enumerable.Range(0, count).Select(i => new Entry(
            RandomBytes(random, random.Next(5) == 0 ? 1 : random.Next(1, 30)),
            (ulong)i,
            new((ulong)random.Next(1, 20)),
            random.Next(4) == 0 ? new((ulong)random.Next(20, 40)) : TransactionSequence.None,
            random.Next(3) == 0 ? RandomBytes(random, random.Next(1, 60)) : [])).ToArray();
        await using var expectedHarness = new IndexTestHarness();
        await using var harness = new IndexTestHarness();
        var expected = await CreateAsync(expectedHarness);
        var index = await CreateAsync(harness);
        using (var bracket = expectedHarness.Storage.BeginTransaction())
        {
            foreach (var entry in entries)
            {
                await expected.InsertVersionAsync(bracket, new(entry.Key), entry.Reference, entry.Writer, entry.Deleter, entry.Payload);
            }
            bracket.Commit();
        }
        var budget = new EntryRunBudget(limit);
        int runs = 0;

        // Act
        using (var run = budget.Open())
        {
            foreach (var entry in entries)
            {
                if (Add(run, entry)) { continue; }
                await InsertAsync(run);
                Add(run, entry).ShouldBeTrue();
            }
            await InsertAsync(run);
        }

        // Assert
        BTreeEntries.Read(harness, index).ShouldBe(BTreeEntries.Read(expectedHarness, expected));
        runs.ShouldBeGreaterThanOrEqualTo(leastRuns);
        budget.Peak.ShouldBeLessThanOrEqualTo(limit);
        budget.Used.ShouldBe(0);

        async Task InsertAsync(IndexEntryRun run)
        {
            runs++;
            run.Sort();
            using var bracket = harness.Storage.BeginTransaction();
            for (int i = 0; i < run.Count; i++) { await run.InsertAsync(index, bracket, i, CancellationToken.None); }
            bracket.Commit();
            run.Clear();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should refuse an entry past its half of the budget and take it once empty")]
    public void TryAdd_FullRun_ShouldRefuseUntilCleared()
    {
        // Arrange
        const long limit = 256 * 1024;
        var budget = new EntryRunBudget(limit);
        using var run = budget.Open();
        int count = 0;

        // Act
        while (run.TryAdd(IndexKey.FromInt64(count), (ulong)count, new(1), TransactionSequence.None, default)) { count++; }
        long held = budget.Used;
        bool again = run.TryAdd(IndexKey.FromInt64(count), 0, new(1), TransactionSequence.None, default);
        run.Clear();
        int second = 0;
        while (run.TryAdd(IndexKey.FromInt64(second), 0, new(1), TransactionSequence.None, default)) { second++; }

        // Assert: 40 bytes for each entry of eight key bytes, and most of the half in use.
        again.ShouldBeFalse();
        held.ShouldBeLessThanOrEqualTo(limit / 2);
        (count * 40L).ShouldBeInRange(limit / 2 * 3 / 4, limit / 2);
        second.ShouldBeGreaterThanOrEqualTo(count);
        budget.Used.ShouldBeLessThanOrEqualTo(limit / 2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should end early instead of refusing when the statement holds other memory")]
    public void TryAdd_OtherMemoryHeld_ShouldEndRunEarly()
    {
        // Arrange: the run may take 128 KiB, but only 20 KiB are left in the budget.
        const long limit = 256 * 1024;
        var budget = new EntryRunBudget(limit) { Used = limit - 20 * 1024 };
        using var run = budget.Open();
        int count = 0;

        // Act
        while (run.TryAdd(IndexKey.FromInt64(count), (ulong)count, new(1), TransactionSequence.None, default)) { count++; }

        // Assert
        count.ShouldBeInRange(64, 512);
        budget.Peak.ShouldBeLessThanOrEqualTo(limit);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should use its memory again when long keys follow short ones")]
    public void Clear_LongKeysAfterShortKeys_ShouldChangeProportion()
    {
        // Arrange
        var budget = new EntryRunBudget(256 * 1024);
        using var run = budget.Open();
        var shortKey = new IndexKey(new byte[1]);
        var longKey = new IndexKey(new byte[200]);
        Fill(shortKey).ShouldBeGreaterThan(3_000);
        run.Clear();
        Fill(longKey);
        run.Clear();

        // Act
        int count = Fill(longKey);

        // Assert: 232 bytes for each entry.
        (count * 232L).ShouldBeInRange(96 * 1024, 128 * 1024);

        int Fill(IndexKey key)
        {
            int added = 0;
            while (run.TryAdd(key, (ulong)added, new(1), TransactionSequence.None, default)) { added++; }
            return added;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should give both arrays back for an entry that is longer than all of its bytes")]
    public void TryAdd_LongEntryAfterClear_ShouldReleaseBothArrays()
    {
        // Arrange: 3 KiB of the 8 KiB belong to the rest of the statement, and the emptied run keeps 3,696 bytes.
        var budget = new EntryRunBudget(8 * 1024) { Used = 3 * 1024 };
        using var run = budget.Open();
        var shortKey = new IndexKey(new byte[20]);
        while (run.TryAdd(shortKey, 1, new(1), TransactionSequence.None, default)) { }
        run.Clear();
        long kept = budget.Used;

        // Act
        bool added = run.TryAdd(new(new byte[BTreeIndex.MaxKeyLength]), 1, new(1), TransactionSequence.None,
            new byte[1024]);

        // Assert
        added.ShouldBeTrue();
        kept.ShouldBe(3 * 1024 + 3_696);
        budget.Used.ShouldBe(3 * 1024 + 2 * 2_072);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should reserve what it allocates")]
    public void TryAdd_GrowingRun_ShouldReserveAllocatedBytes()
    {
        // Arrange: the first run loads and compiles the code.
        Fill(new EntryRunBudget(1024 * 1024));
        var budget = new EntryRunBudget(1024 * 1024);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        Fill(budget);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert: the run itself, its three delegates and the ends of the arrays take less than 1 KiB.
        budget.Reserved.ShouldBeGreaterThan(512 * 1024);
        (allocated - budget.Reserved).ShouldBeInRange(0, 1024);

        static void Fill(EntryRunBudget budget)
        {
            using var run = budget.Open();
            var key = new IndexKey(new byte[13]);
            while (run.TryAdd(key, 1, new(1), TransactionSequence.None, default)) { }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should stay below 128 MiB under any budget")]
    public void TryAdd_HugeBudget_ShouldStayBelowLongestRun()
    {
        // Arrange
        const long longest = 128L * 1024 * 1024;
        var budget = new EntryRunBudget(long.MaxValue);
        using var run = budget.Open();
        var key = new IndexKey(new byte[BTreeIndex.MaxKeyLength]);
        var payload = new byte[1024];
        int count = 0;

        // Act
        while (run.TryAdd(key, (ulong)count, new(1), TransactionSequence.None, payload)) { count++; }

        // Assert
        (count * 2_080L).ShouldBeInRange(longest * 3 / 4, longest);
        budget.Used.ShouldBeLessThanOrEqualTo(longest);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should take a 1,024-byte key and 1,024-byte payload one at a time under a small budget")]
    public void TryAdd_KilobyteKeyAndPayloadSmallBudget_ShouldHoldOneEntry()
    {
        // Arrange: 2,048 bytes for the entry and 2,072 for the first 64 places.
        var budget = new EntryRunBudget(4_600);
        using var run = budget.Open();
        var key = new IndexKey(new byte[BTreeIndex.MaxKeyLength]);
        var payload = new byte[1024];

        // Act
        bool first = run.TryAdd(key, 1, new(1), TransactionSequence.None, payload);
        bool second = run.TryAdd(key, 2, new(1), TransactionSequence.None, payload);
        run.Clear();
        bool third = run.TryAdd(key, 2, new(1), TransactionSequence.None, payload);

        // Assert
        first.ShouldBeTrue();
        second.ShouldBeFalse();
        third.ShouldBeTrue();
        run.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should pass on the refusal of an entry that does not fit in the budget")]
    public void TryAdd_BudgetBelowOneEntry_ShouldThrowRefusal()
    {
        // Arrange
        var budget = new EntryRunBudget(2_500);
        var run = budget.Open();

        // Act
        var refusal = Should.Throw<InvalidOperationException>(() =>
            run.TryAdd(IndexKey.FromInt64(1), 1, new(1), TransactionSequence.None, new byte[1024]));
        run.Dispose();

        // Assert
        refusal.Message.ShouldBe("over the budget");
        budget.Used.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should order equal keys by reference and writer")]
    public async Task Sort_EqualKeys_ShouldOrderByReferenceAndWriter()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        var budget = new EntryRunBudget(64 * 1024);
        using var run = budget.Open();
        foreach (var (reference, writer) in new[] { (7UL, 3UL), (2UL, 9UL), (7UL, 1UL), (2UL, 4UL) })
        {
            run.TryAdd(IndexKey.FromInt64(5), reference, new(writer), TransactionSequence.None, default).ShouldBeTrue();
        }
        run.TryAdd(IndexKey.FromInt64(4), 8, new(1), TransactionSequence.None, default).ShouldBeTrue();

        // Act
        run.Sort();
        var last = new List<(ulong Reference, ulong Writer)>();
        using (var bracket = harness.Storage.BeginTransaction())
        {
            for (int i = 0; i < run.Count; i++)
            {
                await run.InsertAsync(index, bracket, i, CancellationToken.None);
                var entry = BTreeEntries.Read(harness, index)[^1];
                last.Add((entry.Reference, entry.Writer));
            }
            bracket.Commit();
        }

        // Assert: every entry went to the end of the tree.
        last.ShouldBe([(8, 1), (2, 4), (2, 9), (7, 1), (7, 3)]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should order equal keys although the keys arrive in order")]
    public void Sort_EqualKeysInAscendingInput_ShouldOrderByReference()
    {
        // Arrange
        using var run = new EntryRunBudget(64 * 1024).Open();
        foreach (var (key, reference) in new[] { (1L, 1UL), (2L, 9UL), (2L, 3UL), (4L, 4UL) })
        {
            run.TryAdd(IndexKey.FromInt64(key), reference, new(1), TransactionSequence.None, default).ShouldBeTrue();
        }

        // Act
        run.Sort();

        // Assert
        run.Entries().Select(entry => entry.EntryReference).ShouldBe([1UL, 3UL, 9UL, 4UL]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should put a key before the longer ones that start with it")]
    public void Sort_EqualFirstBytes_ShouldOrderByLengthAndLaterBytes()
    {
        // Arrange
        using var run = new EntryRunBudget(64 * 1024).Open();
        byte[][] keys =
        [
            [3, 0, 0, 0, 0, 0, 0, 0, 1],
            [3, 0],
            [3, 0, 0, 0, 0, 0, 0, 0],
            [3, 0, 0, 0, 0, 0, 0, 0, 0],
            [3],
            [3, 0, 0, 0, 0, 0, 0, 0, 0, 1],
        ];
        for (int i = 0; i < keys.Length; i++)
        {
            run.TryAdd(new(keys[i]), (ulong)i, new(1), TransactionSequence.None, default).ShouldBeTrue();
        }

        // Act
        run.Sort();

        // Assert
        run.Entries().Select(entry => entry.EntryReference).ShouldBe([4UL, 1UL, 2UL, 3UL, 5UL, 0UL]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Entry run: Should sort keys that start alike like whole keys")]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 8)]
    [InlineData(4, 43)]
    public void Sort_KeysThatStartAlike_ShouldMatchComparisonOfWholeKeys(int seed, int shared)
    {
        // Arrange: three different bytes, so many keys stay equal over several times eight bytes.
        var random = new Random(seed);
        byte[] start = RandomBytes(random, shared);
        var entries = Enumerable.Range(0, 4_000).Select(_ => (
            Key: (byte[])[.. start, .. Enumerable.Range(0, random.Next(28)).Select(_ => (byte)(random.Next(3) * 127))],
            Reference: (ulong)random.Next(3),
            Writer: (ulong)random.Next(1, 4),
            Step: (uint)random.Next(3))).ToArray();
        var expected = entries
            .OrderBy(entry => entry.Key, Comparer<byte[]>.Create((left, right) => left.AsSpan().SequenceCompareTo(right)))
            .ThenBy(entry => entry.Reference).ThenBy(entry => entry.Writer).ThenBy(entry => entry.Step)
            .Select(entry => (Convert.ToHexString(entry.Key), entry.Reference, entry.Writer, entry.Step));
        using var run = new EntryRunBudget(16 * 1024 * 1024).Open();
        foreach (var (key, reference, writer, step) in entries)
        {
            run.TryAdd(new(key), reference, new(writer), TransactionSequence.None, default, step).ShouldBeTrue();
        }

        // Act
        run.Sort();

        // Assert
        run.Entries().Select(entry => (Convert.ToHexString(entry.Key.Encoded.Span), entry.EntryReference,
            entry.Version.Writer.Value, entry.Version.Step)).ShouldBe(expected);
    }

    private static async Task<BTreeIndex> CreateAsync(IndexTestHarness harness)
    {
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("run"));
        await harness.CommitAsync(setup);
        return index;
    }

    private static bool Add(IndexEntryRun run, Entry entry)
        => run.TryAdd(new(entry.Key), entry.Reference, entry.Writer, entry.Deleter, entry.Payload);

    private static byte[] RandomBytes(Random random, int length)
    {
        var bytes = new byte[length];
        random.NextBytes(bytes);
        return bytes;
    }

    private sealed record Entry(byte[] Key, ulong Reference, TransactionSequence Writer, TransactionSequence Deleter, byte[] Payload);
}
