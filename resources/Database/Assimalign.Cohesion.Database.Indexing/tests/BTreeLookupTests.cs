using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

/// <summary>
/// The point lookup agrees with a cursor over the same key, the range estimate stays near the count, and
/// a sampled key stands near its place.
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
        Should.Throw<ArgumentNullException>(() => index.TryFindVisible(null!, default, out _, out _));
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
            { await index.EraseAsync(bracket, IndexKey.FromInt64(5), reference, new(writer.Sequence, 0)); }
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

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Lookup: tells whether a snapshot sees another entry of the key")]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    [InlineData(false, 1)]
    public async Task TryFindVisible_KeysWithSeveralEntries_ShouldTellAsTheCursorDoes(bool unique, int seed)
    {
        // Arrange: rows without an index, which can share a key, and snapshots of any time.
        const int keys = 12;
        var random = new Random(seed);
        await using var harness = new IndexTestHarness();
        var rows = new List<(int Key, ulong Reference, TransactionSequence Writer, TransactionSequence Deleter)>();
        var readers = new List<TransactionContext>();
        ulong next = 1;
        for (int round = 0; round < 40; round++)
        {
            var writer = await harness.BeginAsync();
            int key = random.Next(keys);
            for (int i = 0; i < rows.Count; i++)
            { if (rows[i].Key == key && rows[i].Deleter == TransactionSequence.None && random.Next(2) == 0) { rows[i] = rows[i] with { Deleter = writer.Sequence }; } }
            rows.Add((key, random.Next(2) == 0 ? next++ : 1_000_000 - next++, writer.Sequence, TransactionSequence.None));
            await harness.CommitAsync(writer);
            if (round % 4 == 0) { readers.Add(await harness.BeginAsync()); }
        }
        var builder = await harness.BeginAsync();
        var cleaner = await harness.BeginAsync();
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Deleter == TransactionSequence.None && rows.FindIndex(i + 1, row => row.Key == rows[i].Key) >= 0)
            { rows[i] = rows[i] with { Deleter = cleaner.Sequence }; }
        }
        await harness.CommitAsync(cleaner);

        // The index comes with the live rows of distinct keys and the versions before them. Its creator
        // began before the last deletions, so it still sees what they deleted.
        var index = await harness.IndexManager.CreateIndexAsync(builder, 1, new IndexDefinition("ix_late", IsUnique: unique));
        foreach (var row in rows)
        { await index.InsertVersionAsync(harness.GetStorageTransaction(builder), IndexKey.FromInt64(row.Key), row.Reference, row.Writer, row.Deleter); }

        // Act and assert: other transactions write on, and so do the readers, over what they still see.
        int several = 0, single = 0;
        readers.Add(builder);
        await CheckAsync();
        readers.Remove(builder);
        await harness.CommitAsync(builder);
        for (int round = 0; round < 60; round++)
        {
            var writer = round % 3 == 0 ? readers[random.Next(readers.Count)] : await harness.BeginAsync();
            int key = random.Next(keys);
            if (rows.FindIndex(row => row.Key == key && row.Deleter == TransactionSequence.None) is >= 0 and var live &&
                (unique || random.Next(2) == 0))
            {
                await index.DeleteAsync(writer, IndexKey.FromInt64(key), rows[live].Reference);
                rows[live] = rows[live] with { Deleter = writer.Sequence };
            }
            if (random.Next(3) != 0)
            {
                ulong reference = random.Next(2) == 0 ? next++ : 1_000_000 - next++;
                await index.InsertAsync(writer, IndexKey.FromInt64(key), reference);
                rows.Add((key, reference, writer.Sequence, TransactionSequence.None));
            }
            await CheckAsync();
            await harness.CommitAsync(writer);
            if (readers.Remove(writer) || round % 5 == 0) { readers.Add(await harness.BeginAsync()); }
            await CheckAsync();
        }
        several.ShouldBeGreaterThan(100);
        single.ShouldBeGreaterThan(1_000);

        async Task CheckAsync()
        {
            foreach (var reader in readers)
            {
                for (int key = 0; key < keys; key++)
                {
                    var encoded = IndexKey.FromInt64(key);
                    var references = new List<ulong>();
                    await using (var cursor = index.OpenCursor(reader.Snapshot, new IndexKeyRange(encoded, encoded, true, true)))
                    { while (await cursor.MoveNextAsync()) { references.Add(cursor.CurrentEntryReference); } }

                    index.TryFindVisible(reader.Snapshot, encoded.Encoded.Span, out ulong found, out bool hasOthers).ShouldBe(references.Count != 0);
                    index.TryFindVisible(reader.Snapshot, encoded.Encoded.Span, out ulong first).ShouldBe(references.Count != 0);
                    hasOthers.ShouldBe(references.Count > 1);
                    found.ShouldBe(references.Count == 0 ? 0 : references[^1]);
                    first.ShouldBe(found);
                    index.TryReadVisible(reader.Snapshot, encoded.Encoded.Span, out var entry, out bool more)
                        .ShouldBe(references.Count != 0);
                    entry.EntryReference.ShouldBe(found);
                    more.ShouldBe(hasOthers);
                    if (references.Count > 1) { several++; } else { single += references.Count; }
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Lookup: passes over the old versions of a key only where one of them can be visible")]
    public async Task TryFindVisible_ManyVersionsOfOneKey_ShouldReadFewEntries()
    {
        // Arrange: a snapshot from the middle of the versions keeps them from being pruned.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_hot", IsUnique: true));
        var key = IndexKey.FromInt64(5);
        await index.InsertAsync(setup, key, 1);
        await harness.CommitAsync(setup);
        TransactionContext? old = null;
        for (ulong reference = 2; reference <= 1_000; reference++)
        {
            var writer = await harness.BeginAsync();
            await index.DeleteAsync(writer, key, reference - 1);
            await index.InsertAsync(writer, key, reference);
            await harness.CommitAsync(writer);
            if (reference == 500) { old = await harness.BeginAsync(); }
        }
        var own = await harness.BeginAsync();

        // Act
        int newest = Read(own, 1_000);
        int middle = Read(old!, 500);
        await index.DeleteAsync(own, key, 1_000);
        await index.InsertAsync(own, key, 1_001);
        int written = Read(own, 1_001);

        // Assert: the writer itself could still see a version that another transaction deleted.
        newest.ShouldBeLessThan(60);
        middle.ShouldBeGreaterThan(500);
        written.ShouldBeGreaterThan(500);

        int Read(TransactionContext transaction, ulong expected)
        {
            // The hook belongs to the process, and other tests read their own indexes at the same time.
            int entries = 0, reader = Environment.CurrentManagedThreadId;
            BTreeIndex.EntryAccessed = () => { if (Environment.CurrentManagedThreadId == reader) { entries++; } };
            try
            {
                index.TryFindVisible(transaction.Snapshot, key.Encoded.Span, out ulong reference, out bool hasOthers).ShouldBeTrue();
                reference.ShouldBe(expected);
                hasOthers.ShouldBeFalse();
            }
            finally { BTreeIndex.EntryAccessed = null; }
            return entries;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Estimate: a range of any size stays near its count")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EstimateRange_RangesOfEverySize_ShouldStayNearTheCount(bool ascending)
    {
        // Arrange
        const int entries = 120_000;
        await using var harness = new IndexTestHarness();
        var index = await FillAsync(harness, entries, ascending);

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

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sample: a key stands near its place in the index")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrySampleKey_PlacesOfALargeTree_ShouldFollowTheOrder(bool ascending)
    {
        // Arrange
        const int entries = 120_000;
        await using var harness = new IndexTestHarness();
        var index = await FillAsync(harness, entries, ascending);

        // Act
        var found = new long[101];
        for (int i = 0; i < found.Length; i++)
        {
            index.TrySampleKey(i / 100d, out var key).ShouldBeTrue();
            found[i] = Number(key);
        }

        // Assert
        found[0].ShouldBe(0);
        found[^1].ShouldBe(entries - 1);
        for (int i = 1; i < found.Length; i++)
        {
            found[i].ShouldBeGreaterThan(found[i - 1]);
            found[i].ShouldBeInRange((long)((i / 100d - 0.25) * entries), (long)((i / 100d + 0.25) * entries), $"place {i} of 100");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sample: a few keys tell how many entries share the first part of a key")]
    public async Task TrySampleKey_EntriesWithOneFirstPart_ShouldLeadToTheirNumber()
    {
        // Arrange: 400 first parts with 120 entries each.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_sample"));
        for (int i = 0; i < 48_000; i++)
        {
            byte[] bytes = [.. IndexKey.FromInt64(i % 400).Encoded.Span, .. IndexKey.FromInt64(i).Encoded.Span];
            await index.InsertAsync(setup, new IndexKey(bytes), (ulong)i + 1);
        }
        await harness.CommitAsync(setup);

        for (int i = 0; i < 5; i++)
        {
            // Act
            index.TrySampleKey((i + 0.5) / 5, out var key).ShouldBeTrue();
            var part = new IndexKey(key.Encoded[..8]);

            // Assert
            index.EstimateRange(new IndexKeyRange(part, IndexKey.FromInt64(Number(part) + 1), true, false)).ShouldBe(120);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sample: every place finds the only entry until it is pruned")]
    public async Task TrySampleKey_OneEntry_ShouldBeFoundUntilItIsPruned()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_sample"));

        // Act and assert
        index.TrySampleKey(0.5, out var none).ShouldBeFalse();
        none.Length.ShouldBe(0);
        await index.InsertAsync(setup, IndexKey.FromInt64(7), 1);
        await harness.CommitAsync(setup);
        var deleter = await harness.BeginAsync();
        await index.DeleteAsync(deleter, IndexKey.FromInt64(7), 1);
        await harness.CommitAsync(deleter);
        foreach (double place in new[] { 0, 0.3, 0.999, 1 })
        {
            index.TrySampleKey(place, out var key).ShouldBeTrue();
            Number(key).ShouldBe(7);
        }
        (await harness.IndexManager.PruneAsync(new TransactionSequence(deleter.Sequence.Value + 1))).ShouldBe(1);
        index.TrySampleKey(1, out _).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sample: a place outside the index is refused")]
    [InlineData(-0.001)]
    [InlineData(1.001)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    public async Task TrySampleKey_PlaceOutsideTheIndex_ShouldThrow(double place)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await FillAsync(harness, 10, ascending: true);

        // Act and assert
        Should.Throw<ArgumentOutOfRangeException>(() => index.TrySampleKey(place, out _)).ParamName.ShouldBe("place");
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Lookup: a hit and an estimate allocate their page handles only")]
    [InlineData(false, false, 2)]
    [InlineData(true, false, 11)]
    [InlineData(true, true, 2)]
    public async Task TryFindVisible_RepeatedLookups_ShouldAllocatePageHandlesOnly(bool estimate, bool point, int pages)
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
        for (int round = 0; round < 5; round++) { smallest = Math.Min(smallest, Measure(index, reader.Snapshot, estimate, point)); }

        // Assert
        smallest.ShouldBeLessThanOrEqualTo(pages * 48);
    }

    // Ascending keys fill the leaves, shuffled ones leave them two thirds full.
    private static async Task<BTreeIndex> FillAsync(IndexTestHarness harness, int entries, bool ascending)
    {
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
        return index;
    }

    // The value that IndexKey.FromInt64 encoded.
    private static long Number(IndexKey key) => (long)(BinaryPrimitives.ReadUInt64BigEndian(key.Encoded.Span) ^ 0x8000_0000_0000_0000UL);

    private static long Measure(BTreeIndex index, TransactionSnapshot snapshot, bool estimate, bool point)
    {
        const int rounds = 200;
        Span<byte> key = stackalloc byte[IndexKey.FromInt64(2_500).Length];
        IndexKey.FromInt64(2_500).Encoded.Span.CopyTo(key);
        var range = point
            ? new IndexKeyRange(IndexKey.FromInt64(2_500), IndexKey.FromInt64(2_500), true, true)
            : new IndexKeyRange(IndexKey.FromInt64(10), IndexKey.FromInt64(4_000));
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
