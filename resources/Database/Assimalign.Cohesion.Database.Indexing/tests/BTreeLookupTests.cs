using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

/// <summary>
/// The point lookup agrees with a cursor over the same key, and the range estimate stays near the count.
/// </summary>
public sealed class BTreeLookupTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Lookup: every snapshot finds the version a cursor finds")]
    public async Task TryFindVisible_VersionsOfManyKeys_ShouldAgreeWithTheCursor()
    {
        // Arrange: hot keys whose versions span leaves, single versions, deleted keys and an open writer.
        var random = new Random(1535);
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(seed, 1, new IndexDefinition("ix_lookup"));
        await harness.CommitAsync(seed);
        var live = new Dictionary<int, ulong>();
        var readers = new List<TransactionContext>();
        ulong next = 1;
        for (int round = 0; round < 60; round++)
        {
            var writer = await harness.BeginAsync();
            for (int i = 0; i < 100; i++)
            {
                int key = random.Next(3) == 0 ? random.Next(4) : random.Next(4, 900);
                if (live.Remove(key, out ulong old)) { await index.DeleteAsync(writer, IndexKey.FromInt64(key), old); }
                if (random.Next(8) == 0) { continue; }
                // References fall as well as rise, as they do when a store reuses record slots.
                ulong reference = random.Next(2) == 0 ? next++ : 1_000_000 - next++;
                await index.InsertAsync(writer, IndexKey.FromInt64(key), reference);
                live.Add(key, reference);
            }
            if (round % 20 == 10) { readers.Add(await harness.Manager.BeginAsync()); }
            if (round != 59) { await harness.CommitAsync(writer); }
        }
        readers.Add(await harness.Manager.BeginAsync());

        // Act and assert
        int found = 0;
        foreach (var reader in readers)
        {
            for (int key = -1; key <= 900; key++)
            {
                var encoded = IndexKey.FromInt64(key);
                await using var cursor = index.OpenCursor(reader.Snapshot, new IndexKeyRange(encoded, encoded, true, true));
                bool expected = await cursor.MoveNextAsync();
                index.TryFindVisible(reader.Snapshot, encoded.Encoded.Span, out ulong reference).ShouldBe(expected);
                reference.ShouldBe(expected ? cursor.CurrentEntryReference : 0);
                if (expected) { found++; (await cursor.MoveNextAsync()).ShouldBeFalse(); }
            }
        }
        found.ShouldBeGreaterThan(1_000);
        Should.Throw<ArgumentNullException>(() => index.TryFindVisible(null!, default, out _));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Lookup: leaves emptied by undo are walked, not read as the end")]
    public async Task TryFindVisible_EmptyLeavesBeforeTheKey_ShouldFindItsEntry()
    {
        // Arrange: one key with versions on many leaves, all but the first of them erased again.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_lookup"));
        await index.InsertAsync(setup, IndexKey.FromInt64(5), 1);
        await harness.CommitAsync(setup);
        var writer = await harness.BeginAsync();
        for (ulong reference = 2; reference < 2_000; reference++) { await index.InsertAsync(writer, IndexKey.FromInt64(5), reference); }
        await harness.LogicalRollbackAsync(writer, async bracket =>
        {
            for (ulong reference = 2; reference < 2_000; reference++)
            { await index.EraseAsync(bracket, IndexKey.FromInt64(5), reference, writer.Sequence); }
        });
        var reader = await harness.Manager.BeginAsync();

        // Act
        bool hit = index.TryFindVisible(reader.Snapshot, IndexKey.FromInt64(5).Encoded.Span, out ulong location);
        bool miss = index.TryFindVisible(reader.Snapshot, IndexKey.FromInt64(6).Encoded.Span, out ulong none);

        // Assert
        hit.ShouldBeTrue();
        location.ShouldBe(1UL);
        miss.ShouldBeFalse();
        none.ShouldBe(0UL);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Estimate: a range of any size stays near its count")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EstimateRange_RangesOfEverySize_ShouldStayNearTheCount(bool ascending)
    {
        // Arrange: ascending keys fill the leaves, shuffled ones leave them two thirds full.
        const int entries = 120_000;
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_estimate"));
        await harness.CommitAsync(setup);
        var keys = Enumerable.Range(0, entries).ToArray();
        if (!ascending) { new Random(1535).Shuffle(keys); }
        foreach (int[] chunk in keys.Chunk(10_000))
        {
            using var build = harness.Storage.BeginTransaction();
            foreach (int key in chunk)
            { await index.InsertVersionAsync(build, IndexKey.FromInt64(key), (ulong)key, setup.Sequence, TransactionSequence.None); }
            build.Commit();
        }

        // Act and assert
        IndexKeyRange Range(int from, int to) => new(IndexKey.FromInt64(from), IndexKey.FromInt64(to), true, false);
        index.EstimateRange(Range(500, 500)).ShouldBe(0);
        index.EstimateRange(Range(500, 400)).ShouldBe(0);
        index.EstimateRange(Range(entries, entries + 10)).ShouldBe(0);
        index.EstimateRange(new IndexKeyRange(IndexKey.FromInt64(7), IndexKey.FromInt64(7), true, true)).ShouldBe(1);
        index.EstimateRange(IndexKeyRange.All).ShouldBeInRange((long)(entries * 0.8), (long)(entries * 1.25));
        var random = new Random(8);
        foreach (int size in new[] { 1, 10, 100, 300, 1_000, 5_000, 20_000, 60_000 })
        {
            for (int i = 0; i < 40; i++)
            {
                int from = random.Next(entries - size);
                // A few leaves are all read, so a short range is exact.
                double error = size <= 300 ? 0 : 0.25;
                index.EstimateRange(Range(from, from + size)).ShouldBeInRange(
                    (long)(size * (1 - error)), (long)(size * (1 + error)), $"{size} from {from}");
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Estimate: full leaves at the start of a range count for themselves only")]
    public async Task EstimateRange_FullLeavesAtTheStart_ShouldStayNearTheCount()
    {
        // Arrange: a larger key keeps every split in the middle, so the leaves stay half full.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_estimate"));
        await index.InsertAsync(setup, IndexKey.FromInt64(1_000_000), 1);
        for (int key = 0; key < 60_000; key++) { await index.InsertAsync(setup, IndexKey.FromInt64(key), (ulong)key + 1); }

        // Act and assert: second versions fill the first leaves of the range one after the other.
        for (int added = 0; added <= 400; added++)
        {
            // The path to the end takes other interior nodes, and with some there is no node between the paths.
            for (int end = 5_000; end <= 60_000; end += 5_000)
            {
                var range = new IndexKeyRange(IndexKey.FromInt64(0), IndexKey.FromInt64(end), true, false);
                index.EstimateRange(range).ShouldBeInRange(
                    (long)((end + added) * 0.85), (long)((end + added) * 1.15), $"{added} added before {end}");
            }
            await index.InsertAsync(setup, IndexKey.FromInt64(added), (ulong)(100_000 + added));
        }
        await harness.CommitAsync(setup);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Lookup: a hit and an estimate allocate their page handles only")]
    [InlineData(false, 2)]
    [InlineData(true, 12)]
    public async Task TryFindVisible_RepeatedLookups_ShouldAllocatePageHandlesOnly(bool estimate, int pages)
    {
        // Arrange: the tree has a root over its leaves.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_lookup"));
        for (int i = 0; i < 5_000; i++) { await index.InsertAsync(setup, IndexKey.FromInt64(i), (ulong)i + 1); }
        await harness.CommitAsync(setup);
        var reader = await harness.Manager.BeginAsync();

        // Act: the smallest of several rounds leaves out tiered compilation.
        long smallest = long.MaxValue;
        for (int round = 0; round < 5; round++) { smallest = Math.Min(smallest, Measure(index, reader.Snapshot, estimate)); }

        // Assert
        smallest.ShouldBeLessThanOrEqualTo(pages * 48);
    }

    private static long Measure(BTreeIndex index, TransactionSnapshot snapshot, bool estimate)
    {
        const int rounds = 200;
        Span<byte> key = stackalloc byte[IndexKey.FromInt64(2_500).Length];
        IndexKey.FromInt64(2_500).Encoded.Span.CopyTo(key);
        var range = new IndexKeyRange(IndexKey.FromInt64(10), IndexKey.FromInt64(4_000));
        int answered = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < rounds; i++)
        {
            if (estimate ? index.EstimateRange(range) > 0 : index.TryFindVisible(snapshot, key, out _)) { answered++; }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        answered.ShouldBe(rounds);
        return allocated / rounds;
    }
}
