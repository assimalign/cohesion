using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class BTreeBulkBuildTests
{
    private const ulong owner = 5;
    private const int journalLimit = 16 * 1024 * 1024;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: seeded trees read like inserted trees before and after writes and pruning")]
    [InlineData(11, 30_000, 0, 8)]
    [InlineData(12, 6_000, 40, 8)]
    [InlineData(13, 3_000, 1_000, 8)]
    [InlineData(14, 2_000, 1_000, 1)]
    [InlineData(15, 900, 300, 3)]
    public async Task BulkBuild_RandomEntries_ShouldReadLikeInsertedTree(int seed, int count, int prefix, int batchLeaves)
    {
        // Arrange: few distinct keys give long runs whose separators need the entry reference.
        var random = new Random(seed);
        var entries = Enumerable.Range(0, count)
            .Select(i => (Key: Key(random.Next(i % 3 == 0 ? count : 8), prefix), Reference: (ulong)random.Next(count), Writer: new TransactionSequence((ulong)random.Next(1, 30))))
            .Distinct().ToList();
        await using var insertedStorage = new IndexTestHarness();
        await using var builtStorage = new IndexTestHarness();
        var inserted = await CreateAsync(insertedStorage);
        var built = await CreateAsync(builtStorage);
        foreach (var chunk in entries.Chunk(256))
        {
            using var bracket = insertedStorage.Storage.BeginTransaction();
            foreach (var entry in chunk) { await inserted.InsertVersionAsync(bracket, entry.Key, entry.Reference, entry.Writer, default); }
            bracket.Commit();
        }

        // Act
        int consumed = built.BulkBuild(Sort(entries), batchLeaves, journalLimit, CancellationToken.None).Sum();

        // Assert
        // A batch takes the entry that no longer fits in its last leaf. The installation writes the rest.
        var shape = Shape(builtStorage, built);
        int batches = (shape.LeafCounts.Count - 1) / batchLeaves;
        consumed.ShouldBe(shape.LeafCounts.Take(batches * batchLeaves).Sum() + (batches == 0 ? 0 : 1));
        shape.LeafCounts.Sum().ShouldBe(entries.Count);
        shape.PageCount.ShouldBeLessThanOrEqualTo(Shape(insertedStorage, inserted).PageCount);
        await CompareAsync(inserted, built, entries, random);

        // Act: later versions, deletes and splits change both trees alike.
        var added = Enumerable.Range(0, count / 3)
            .Select(i => (Key: Key(random.Next(count), prefix), Reference: (ulong)(count + i), Writer: new TransactionSequence(40)))
            .ToList();
        var removed = entries.Where(_ => random.Next(3) == 0).ToList();
        var erased = entries.Except(removed).Where(_ => random.Next(9) == 0).ToList();
        foreach (var (harness, index) in new[] { (insertedStorage, inserted), (builtStorage, built) })
        {
            using (var bracket = harness.Storage.BeginTransaction())
            {
                foreach (var entry in added) { await index.InsertVersionAsync(bracket, entry.Key, entry.Reference, entry.Writer, default); }
                foreach (var entry in erased) { await index.EraseAsync(bracket, entry.Key, entry.Reference, new(entry.Writer, 0)); }
                foreach (var entry in removed)
                {
                    await index.EraseAsync(bracket, entry.Key, entry.Reference, new(entry.Writer, 0));
                    await index.InsertVersionAsync(bracket, entry.Key, entry.Reference, entry.Writer, new TransactionSequence(41));
                }
                bracket.Commit();
            }
        }

        // Assert
        await CompareAsync(inserted, built, entries.Concat(added).ToList(), random);

        // Act
        foreach (var index in new[] { inserted, built })
        {
            while (!index.PruneLeaf(new TransactionSequence(50), CancellationToken.None).Completed) { }
        }

        // Assert
        await CompareAsync(inserted, built, entries.Concat(added).ToList(), random);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: every tree size keeps its shape and takes entries at both ends")]
    public async Task BulkBuild_EverySize_ShouldKeepShapeAndAcceptEntries()
    {
        // Arrange: seven entries fill a leaf and seven separators a branch, so 450 entries need four levels.
        const int largest = 450;
        await using var harness = new IndexTestHarness();
        var heights = new HashSet<int>();

        for (int count = 0; count <= largest; count++)
        {
            var index = await CreateAsync(harness, owner + (ulong)count);

            // Act
            index.BulkBuild(Enumerable.Range(1, count).Select(Entry), 2, journalLimit, CancellationToken.None).Sum().ShouldBeLessThanOrEqualTo(count);
            var shape = Shape(harness, index);
            int pages = harness.Storage.GetOwnerIndexPageCount(owner + (ulong)count);
            using (var bracket = harness.Storage.BeginTransaction())
            {
                foreach (int value in new[] { 0, largest + 1 })
                {
                    var entry = Entry(value);
                    await index.InsertVersionAsync(bracket, entry.Key, entry.EntryReference, entry.Version.Writer, default);
                }
                bracket.Commit();
            }

            // Assert
            shape.LeafCounts.Sum().ShouldBe(count);
            shape.PageCount.ShouldBe(pages, "no page is left outside the tree");
            heights.Add(shape.Height);
            (await ReadAsync(index, IndexKeyRange.All)).Select(entry => entry.Reference)
                .ShouldBe(Enumerable.Range(0, count + 1).Append(largest + 1).Select(value => (ulong)value), $"{count} entries");
        }
        heights.Order().ShouldBe([1, 2, 3, 4]);

        static BTreeBuildEntry Entry(int value)
            => new(Key(value, 1_000), (ulong)value, new(new(3), 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: full leaves and branches keep a tenth of their space free")]
    public async Task BulkBuild_ManyEntries_ShouldKeepTenthOfNodesFree()
    {
        // Arrange: a leaf entry takes 78 bytes and a separator 60, so both levels have full nodes.
        const int capacity = Page.Size - Page.HeaderSize - 32;
        const int reserve = capacity - capacity * PostingIndex.BulkFillPercent / 100;
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);

        // Act
        var entries = Enumerable.Range(1, 30_000)
            .Select(value => new BTreeBuildEntry(Key(value, 40), (ulong)value, new(new(2), 0)));
        index.BulkBuild(entries).Count().ShouldBeGreaterThan(1);

        // Assert
        var shape = Shape(harness, index);
        shape.Height.ShouldBe(3);
        shape.LeastLeafSpace.ShouldBeInRange(reserve - 2, reserve + 78);
        shape.LeastBranchSpace.ShouldBeInRange(reserve - 2, reserve + 60);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: an entry out of order leaves the tree empty")]
    [InlineData("key", 2)]
    [InlineData("reference", 2)]
    [InlineData("writer", 2)]
    [InlineData("same", 2)]
    [InlineData("long", 2)]
    [InlineData("key", 600)]
    [InlineData("reference", 600)]
    [InlineData("writer", 600)]
    [InlineData("same", 600)]
    [InlineData("long", 600)]
    public async Task BulkBuild_InvalidEntry_ShouldLeaveTreeEmpty(string fault, int count)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        var last = new BTreeBuildEntry(Key(count, 40), 9UL, new(new(7), 0));
        var invalid = fault switch
        {
            "key" => last with { Key = Key(count - 1, 40), EntryReference = 10 },
            "reference" => last with { EntryReference = 8, Version = new(new(8), 0) },
            "writer" => last with { Version = new(new(6), 0) },
            "same" => last,
            "long" => last with { Key = new IndexKey(Enumerable.Repeat(byte.MaxValue, BTreeIndex.MaxKeyLength + 1).ToArray()) },
            _ => throw new ArgumentOutOfRangeException(nameof(fault)),
        };
        var entries = Enumerable.Range(1, count - 1)
            .Select(value => new BTreeBuildEntry(Key(value, 40), 9UL, new(new(7), 0)))
            .Append(last).Append(invalid);

        // Act
        var error = Should.Throw<IndexException>(() => index.BulkBuild(entries, 1, journalLimit, CancellationToken.None).ToArray());

        // Assert
        error.Message.ShouldContain(fault == "long" ? "1025" : "CK06108");
        (await ReadAsync(index, IndexKeyRange.All)).ShouldBeEmpty();
        harness.Storage.GetOwnerIndexPageCount(owner).ShouldBe(count == 2 ? 1 : 7);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: the longest key and the largest identity are valid")]
    public async Task BulkBuild_LargestValues_ShouldReadBack()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        var longest = new IndexKey(Enumerable.Repeat(byte.MaxValue, BTreeIndex.MaxKeyLength).ToArray());
        BTreeBuildEntry[] entries =
        [
            new(default, 0, new(new(1), 0)),
            new(default, 0, new(new(2), 0)),
            new(default, ulong.MaxValue, new(new(1), 0)),
            new(longest, 0, new(new(1), 0)),
            new(longest, ulong.MaxValue, new(new(1), 0)),
            new(longest, ulong.MaxValue, new(new(2), 0)),
        ];

        // Act
        int consumed = index.BulkBuild(entries).Sum();

        // Assert
        consumed.ShouldBe(0);
        (await ReadAsync(index, IndexKeyRange.All)).ShouldBe(entries.Select(entry => (Convert.ToHexString(entry.Key.Encoded.Span), entry.EntryReference)));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: a tree that holds an entry refuses the build and keeps it")]
    public async Task BulkBuild_NonemptyTree_ShouldRefuseAndKeepEntry()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertVersionAsync(bracket, Key(1, 0), 1, new(2), default);
            bracket.Commit();
        }

        int reads = 0;
        var entries = Enumerable.Range(2, 1_000).Select(value =>
        {
            reads++;
            return new BTreeBuildEntry(Key(value, 0), (ulong)value, new(new(2), 0));
        });

        // Act
        var error = Should.Throw<IndexException>(() => index.BulkBuild(entries).ToArray());

        // Assert
        error.Message.ShouldContain("CK06109");
        reads.ShouldBe(0);
        (await ReadAsync(index, IndexKeyRange.All)).ShouldHaveSingleItem().Reference.ShouldBe(1UL);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: a write between two batches survives the installation check")]
    public async Task BulkBuild_WriteBetweenBatches_ShouldRefuseInstallationAndKeepWrite()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        var entries = Enumerable.Range(1, 1_000)
            .Select(value => new BTreeBuildEntry(Key(value, 40), (ulong)value, new(new(2), 0)));
        using var build = index.BulkBuild(entries).GetEnumerator();
        build.MoveNext().ShouldBeTrue();
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await index.InsertVersionAsync(bracket, Key(7, 0), 7_000, new(3), default);
            bracket.Commit();
        }

        // Act
        var error = Should.Throw<IndexException>(() => build.MoveNext());

        // Assert
        error.Message.ShouldContain("CK06109");
        (await ReadAsync(index, IndexKeyRange.All)).ShouldHaveSingleItem().Reference.ShouldBe(7_000UL);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: a null source is refused before the enumeration")]
    public async Task BulkBuild_NullEntries_ShouldThrow()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);

        // Act / Assert
        Should.Throw<ArgumentNullException>(() => { index.BulkBuild(null!); }).ParamName.ShouldBe("entries");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: nothing happens before the first advance")]
    public async Task BulkBuild_WithoutEnumeration_ShouldReadNothing()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        int reads = 0;
        var entries = Enumerable.Range(0, 1).Select(value =>
        {
            reads++;
            return new BTreeBuildEntry(Key(value, 0), 1UL, new(new(2), 0));
        });
        int pages = harness.Storage.GetOwnerIndexPageCount(owner);

        // Act
        index.BulkBuild(entries).GetEnumerator().Dispose();

        // Assert
        reads.ShouldBe(0);
        harness.Storage.GetOwnerIndexPageCount(owner).ShouldBe(pages);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: a source can reuse the memory of one key")]
    public async Task BulkBuild_ReusedKeyMemory_ShouldCopyKey()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);

        // Act
        index.BulkBuild(Reusing(), 1, journalLimit, CancellationToken.None).Count().ShouldBeGreaterThan(2);

        // Assert
        (await ReadAsync(index, IndexKeyRange.All)).ShouldBe(Enumerable.Range(0, 2_000).Select(value => (Convert.ToHexString(Key(value, 0).Encoded.Span), (ulong)value)));

        static IEnumerable<BTreeBuildEntry> Reusing()
        {
            var bytes = new byte[sizeof(long)];
            var key = new IndexKey(bytes);
            for (int value = 0; value < 2_000; value++)
            {
                BinaryPrimitives.WriteInt64BigEndian(bytes, value);
                yield return new(key, (ulong)value, new BTreeEntryVersion(new(2), 0));
            }
            bytes.AsSpan().Fill(byte.MaxValue);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: cancellation leaves the tree empty and its pages reclaimable")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BulkBuild_Cancelled_ShouldLeaveTreeEmptyAndReclaimPages(bool atInstallation)
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var index = await CreateAsync(harness);
        int read = 0;
        using var cancellation = new CancellationTokenSource();
        using var build = index.BulkBuild(Entries(), 1, journalLimit, cancellation.Token).GetEnumerator();

        // Act
        build.MoveNext().ShouldBeTrue();
        int consumed = read;
        if (!atInstallation) { cancellation.Cancel(); }
        Should.Throw<OperationCanceledException>(() => { while (build.MoveNext()) { } });

        // Assert
        read.ShouldBe(atInstallation ? 500 : consumed + 1);
        (await ReadAsync(index, IndexKeyRange.All)).ShouldBeEmpty();
        harness.Storage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(1);
        var drop = await harness.BeginAsync();
        await harness.IndexManager.DropIndexAsync(drop, owner, "sorted");
        await harness.CommitAsync(drop);
        while (harness.Storage.GetOwnerIndexPageCount(owner) > 0)
        {
            IndexRetirement.TryFreePages(harness.Storage, owner, 2, CancellationToken.None, out int freed).ShouldBeTrue();
            freed.ShouldBeInRange(1, 2);
        }

        IEnumerable<BTreeBuildEntry> Entries()
        {
            while (read < 500) { yield return new(Key(read++, 40), 1, new(new(2), 0)); }
            if (atInstallation) { cancellation.Cancel(); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sorted build: a batch writes its leaves in one transaction and only a full journal waits")]
    [InlineData(150 * 1024)]
    [InlineData(1)]
    public async Task BulkBuild_LoweredJournalLimit_ShouldConfirmCrossingBatch(int limit)
    {
        // Arrange
        var journal = new CrashSimulationStream(writeThrough: false) { DurableFlushesOnly = true };
        await using var harness = new IndexTestHarness(journal: journal);
        var index = await CreateAsync(harness);
        var entries = Enumerable.Range(1, 5_000)
            .Select(value => new BTreeBuildEntry(Key(value, 40), 1UL, new(new(2), 0)));
        using var build = index.BulkBuild(entries, 8, limit, CancellationToken.None)
            .GetEnumerator();
        long confirmed = harness.Storage.JournalLength;
        int initial = journal.FlushCount;
        int waits = 0, batches = 0;

        // Act / Assert
        bool more;
        do
        {
            long before = harness.Storage.JournalLength;
            int flushes = journal.FlushCount;
            int pages = harness.Storage.GetOwnerIndexPageCount(owner);
            more = build.MoveNext();
            if (more)
            {
                batches++;
                (harness.Storage.GetOwnerIndexPageCount(owner) - pages).ShouldBe(8);
            }
            long after = harness.Storage.JournalLength;
            bool waited = after - confirmed >= limit;
            journal.FlushCount.ShouldBe(waited ? flushes + 1 : flushes);
            if (waited) { confirmed = after; waits++; }
            JournalFrames.UsedLength(journal.CaptureDurable()).ShouldBe(confirmed);
            (after - before).ShouldBeLessThan(100 * 1024);
        } while (more);
        waits.ShouldBeInRange(2, limit == 1 ? batches + 1 : batches - 1);
        (waits == batches + 1).ShouldBe(limit == 1);
        journal.FlushCount.ShouldBe(initial + waits);
    }

    private static async Task<BTreeIndex> CreateAsync(IndexTestHarness harness, ulong objectId = owner)
    {
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, objectId, new IndexDefinition("sorted"));
        await harness.CommitAsync(setup);
        return index;
    }

    private static BTreeShape Shape(IndexTestHarness harness, BTreeIndex index) => BTreeShape.Read(harness.Storage, index.RootPageId);

    // The number at the end makes a separator as long as the key.
    private static IndexKey Key(long value, int prefix)
    {
        var bytes = new byte[prefix + sizeof(long)];
        bytes.AsSpan(0, prefix).Fill(0x5A);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(prefix), value);
        return new IndexKey(bytes);
    }

    private static IEnumerable<BTreeBuildEntry> Sort(
        IEnumerable<(IndexKey Key, ulong Reference, TransactionSequence Writer)> entries)
        => entries.OrderBy(entry => entry.Key).ThenBy(entry => entry.Reference).ThenBy(entry => entry.Writer.Value)
            .Select(entry => new BTreeBuildEntry(entry.Key, entry.Reference, new(entry.Writer, 0)));

    private static async Task<List<(string Key, ulong Reference)>> ReadAsync(BTreeIndex index, IndexKeyRange range, bool reverse = false,
        ulong next = ulong.MaxValue)
    {
        var entries = new List<(string, ulong)>();
        await using var cursor = index.OpenCursor(PostingTestModel.View(0, next), range, reverse);
        while (await cursor.MoveNextAsync()) { entries.Add((Convert.ToHexString(cursor.CurrentKey.Encoded.Span), cursor.CurrentEntryReference)); }
        return entries;
    }

    private static async Task CompareAsync(BTreeIndex expected, BTreeIndex actual,
        List<(IndexKey Key, ulong Reference, TransactionSequence Writer)> known, Random random)
    {
        foreach (ulong next in new[] { 0UL, 15UL, 41UL, ulong.MaxValue })
        {
            (await ReadAsync(actual, IndexKeyRange.All, next: next)).ShouldBe(await ReadAsync(expected, IndexKeyRange.All, next: next));
        }
        (await ReadAsync(actual, IndexKeyRange.All, reverse: true)).ShouldBe(await ReadAsync(expected, IndexKeyRange.All, reverse: true));
        for (int i = 0; i < 60; i++)
        {
            var low = known[random.Next(known.Count)].Key;
            var high = random.Next(3) == 0 ? low : known[random.Next(known.Count)].Key;
            if (low.CompareTo(high) > 0) { (low, high) = (high, low); }
            var range = new IndexKeyRange(low, high, low.Equals(high) || random.Next(2) == 0, low.Equals(high) || random.Next(2) == 0);
            bool reverse = random.Next(2) == 0;
            (await ReadAsync(actual, range, reverse)).ShouldBe(await ReadAsync(expected, range, reverse));
            var view = PostingTestModel.View();
            actual.CountRange(view, range, int.MaxValue, int.MaxValue).Count.ShouldBe(expected.CountRange(view, range, int.MaxValue, int.MaxValue).Count);
        }
    }
}
