using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

/// <summary>
/// Tests for the B+Tree index (#851): point and range scans, splits at volume,
/// MVCC visibility, unique enforcement through the lock manager, tombstone deletes,
/// property-based key ordering, and crash consistency mid-split.
/// </summary>
public class BTreeIndexTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BTree: 1024-byte keys succeed and 1025-byte keys fail (#1266)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertAsync_EncodedKeyLimit_ShouldAccept1024AndReject1025(bool build)
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync();
        await using var lifetime = harness;
        var writer = await harness.BeginAsync();
        var accepted = new IndexKey(new byte[1024]);
        var rejected = new IndexKey(new byte[1025]);

        // Act
        if (build)
        {
            var bracket = harness.GetStorageTransaction(writer);
            await index.InsertVersionAsync(bracket, accepted, 42, writer.Sequence, TransactionSequence.None, CancellationToken.None);
            await Should.ThrowAsync<IndexException>(async () =>
                await index.InsertVersionAsync(bracket, rejected, 43, writer.Sequence, TransactionSequence.None, CancellationToken.None));
        }
        else
        {
            await index.InsertAsync(writer, accepted, 42, CancellationToken.None);
            await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(writer, rejected, 43, CancellationToken.None));
        }
        await harness.CommitAsync(writer);

        // Assert
        BTreeIndex.MaxKeyLength.ShouldBe(1024);
        var reader = await harness.BeginAsync();
        await using var cursor = index.OpenCursor(reader, IndexKeyRange.All);
        (await cursor.MoveNextAsync(CancellationToken.None)).ShouldBeTrue();
        cursor.CurrentKey.Length.ShouldBe(1024);
        cursor.CurrentEntryReference.ShouldBe(42UL);
        (await cursor.MoveNextAsync(CancellationToken.None)).ShouldBeFalse();
        await harness.RollbackAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: latest live lookup includes own writes and follows rollback stamps")]
    public async Task FindLiveEntryAsync_CommitDeleteAndRollback_ShouldReturnCurrentReference()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync(unique: true);
        await using var lifetime = harness;
        var key = IndexKey.FromInt64(42);
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, key, 100, CancellationToken.None);

        // Act / Assert: INSERT holds the exclusive key lock for this transaction.
        ((await index.FindLiveEntryAsync(writer, key, CancellationToken.None))?.EntryReference).ShouldBe(100UL);
        await harness.CommitAsync(writer);
        var deleter = await harness.BeginAsync();
        ((await index.FindLiveEntryAsync(deleter, key, CancellationToken.None))?.EntryReference).ShouldBe(100UL);
        await index.DeleteAsync(deleter, key, 100, CancellationToken.None);
        (await index.FindLiveEntryAsync(deleter, key, CancellationToken.None)).ShouldBeNull();
        await harness.RollbackAsync(deleter);
        var rolledBackInsert = await harness.BeginAsync();
        ((await index.FindLiveEntryAsync(rolledBackInsert, key, CancellationToken.None))?.EntryReference).ShouldBe(100UL);
        var otherKey = IndexKey.FromInt64(43);
        await index.InsertAsync(rolledBackInsert, otherKey, 200, CancellationToken.None);
        ((await index.FindLiveEntryAsync(rolledBackInsert, otherKey, CancellationToken.None))?.EntryReference).ShouldBe(200UL);
        await harness.RollbackAsync(rolledBackInsert);
        var reader = await harness.BeginAsync();
        (await index.FindLiveEntryAsync(reader, otherKey, CancellationToken.None)).ShouldBeNull();
        await harness.RollbackAsync(reader);
        var committedDelete = await harness.BeginAsync();
        await index.DeleteAsync(committedDelete, key, 100, CancellationToken.None);
        await harness.CommitAsync(committedDelete);
        var final = await harness.BeginAsync();
        (await index.FindLiveEntryAsync(final, key, CancellationToken.None)).ShouldBeNull();
        await harness.RollbackAsync(final);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Reference lookup takes and retains the unique key lock")]
    public async Task FindLiveReferenceAsync_LiveKey_ShouldWaitForItsOwnerAndKeepTheLock()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync(unique: true);
        await using var lifetime = harness;
        var key = IndexKey.FromInt64(42);
        var writer = await harness.BeginAsync();
        var reader = await harness.BeginAsync();
        await index.InsertAsync(writer, key, 100, new byte[1000]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var pending = index.FindLiveReferenceAsync(reader, key, timeout.Token);
        pending.IsCompleted.ShouldBeFalse();
        await harness.CommitAsync(writer);
        (await pending).ShouldBe(100UL);

        // Assert
        var other = await harness.BeginAsync();
        harness.LockManager.TryAcquire(other.Sequence, LockResource.Entry(1, key.Hash()), LockMode.Exclusive).ShouldBeFalse();
        await index.DeleteAsync(reader, key, 100);
        (await index.FindLiveReferenceAsync(reader, key)).ShouldBeNull();
        await harness.RollbackAsync(reader);
        (await index.FindLiveReferenceAsync(other, key, timeout.Token)).ShouldBe(100UL);
        await harness.RollbackAsync(other);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: latest live lookup refuses a nonunique index")]
    public async Task FindLiveEntryAsync_NonUniqueIndex_ShouldRefuse()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync();
        await using var lifetime = harness;
        var reader = await harness.BeginAsync();

        // Act / Assert
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await index.FindLiveEntryAsync(reader, IndexKey.FromInt64(1), CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await index.FindLiveReferenceAsync(reader, IndexKey.FromInt64(1), CancellationToken.None));
        await harness.RollbackAsync(reader);
    }

    private static async Task<(IndexTestHarness Harness, BTreeIndex Index)> CreateIndexAsync(bool unique = false)
    {
        var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(
            setup, objectId: 1, new IndexDefinition("ix_test", IndexKind.BTree, unique));
        await harness.CommitAsync(setup);
        return (harness, index);
    }

    private static async Task<List<(long Key, ulong Reference)>> ScanAsync(BTreeIndex index, TransactionContext context, IndexKeyRange range, bool reverse = false)
    {
        var results = new List<(long, ulong)>();
        await using var cursor = index.OpenCursor(context, range, reverse);

        while (await cursor.MoveNextAsync())
        {
            long key = DecodeInt64(cursor.CurrentKey);
            results.Add((key, cursor.CurrentEntryReference));
        }

        return results;
    }

    /// <summary>
    /// Decodes the order-preserving value in a key's last eight bytes: the whole of an
    /// <see cref="IndexKey.FromInt64"/> key, and the tail of a <see cref="WideKey"/>.
    /// </summary>
    private static long DecodeInt64(IndexKey key)
    {
        ulong folded = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(key.Encoded.Span[^8..]);
        return (long)(folded ^ 0x8000_0000_0000_0000UL);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: point lookup returns the inserted entry")]
    public async Task Insert_ThenPointLookup_ShouldReturnEntry()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var transaction = await harness.BeginAsync();
        await index.InsertAsync(transaction, IndexKey.FromInt64(42), 4242);
        await harness.CommitAsync(transaction);

        // Act
        var reader = await harness.BeginAsync();
        var results = await ScanAsync(reader, index, IndexKey.FromInt64(42));

        // Assert
        results.ShouldBe(new[] { (42L, 4242UL) });
    }

    private static Task<List<(long Key, ulong Reference)>> ScanAsync(TransactionContext context, BTreeIndex index, IndexKey exact)
        => ScanAsync(index, context, new IndexKeyRange(exact, exact, IsStartInclusive: true, IsEndInclusive: true));

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - BTree: folded keys seek correctly and enforce unique equality")]
    [InlineData(2, "Alice", "alice")]
    [InlineData(3, "Álice", "alice")]
    public async Task InsertUnique_FoldedString_ShouldSeekAndRejectEquivalentSpelling(byte id, string stored, string equivalent)
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync(unique: true);
        await using var harnessLifetime = harness;
        Collation collation = Collation.FromId(id);
        var first = await harness.BeginAsync();
        await index.InsertAsync(first, IndexKey.FromString(stored, collation), 100, CancellationToken.None);
        await harness.CommitAsync(first);

        // Act / Assert: equality lookup uses different spelling and reaches the same bytes.
        var reader = await harness.BeginAsync();
        IndexKey key = IndexKey.FromString(equivalent, collation);
        await using (var cursor = index.OpenCursor(reader, new IndexKeyRange(key, key, true, true)))
        {
            (await cursor.MoveNextAsync(CancellationToken.None)).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(100UL);
            (await cursor.MoveNextAsync(CancellationToken.None)).ShouldBeFalse();
        }

        var second = await harness.BeginAsync();
        await Should.ThrowAsync<IndexUniqueViolationException>(async () => await index.InsertAsync(second, key, 200, CancellationToken.None));
        await harness.RollbackAsync(second);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: thousands of inserts split pages and stay ordered")]
    public async Task Insert_ManyEntries_ShouldSplitAndPreserveOrder()
    {
        // Arrange: enough sequential entries to force leaf splits and a root split.
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        const int entryCount = 2000;
        var transaction = await harness.BeginAsync();

        for (long i = 0; i < entryCount; i++)
        {
            await index.InsertAsync(transaction, IndexKey.FromInt64(i), (ulong)(i * 10));
        }

        await harness.CommitAsync(transaction);

        // Act
        var reader = await harness.BeginAsync();
        var results = await ScanAsync(index, reader, IndexKeyRange.All);

        // Assert
        results.Count.ShouldBe(entryCount);
        results.Select(x => x.Key).ShouldBe(Enumerable.Range(0, entryCount).Select(i => (long)i));
        results[1234].Reference.ShouldBe(12340UL);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: range and reverse scans respect bounds and inclusivity")]
    public async Task OpenCursor_RangeAndReverse_ShouldRespectBounds()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var transaction = await harness.BeginAsync();
        for (long i = 0; i < 100; i += 10)
        {
            await index.InsertAsync(transaction, IndexKey.FromInt64(i), (ulong)i);
        }
        await harness.CommitAsync(transaction);

        var reader = await harness.BeginAsync();

        // Act: [20, 60) exclusive end, then the same range descending.
        var range = new IndexKeyRange(IndexKey.FromInt64(20), IndexKey.FromInt64(60), IsStartInclusive: true, IsEndInclusive: false);
        var forward = await ScanAsync(index, reader, range);
        var backward = await ScanAsync(index, reader, range, reverse: true);

        // Assert
        forward.Select(x => x.Key).ShouldBe(new[] { 20L, 30L, 40L, 50L });
        backward.Select(x => x.Key).ShouldBe(new[] { 50L, 40L, 30L, 20L });

        // Exclusive start skips the boundary key.
        var exclusiveStart = new IndexKeyRange(IndexKey.FromInt64(20), IndexKey.FromInt64(60), IsStartInclusive: false, IsEndInclusive: true);
        (await ScanAsync(index, reader, exclusiveStart)).Select(x => x.Key).ShouldBe(new[] { 30L, 40L, 50L, 60L });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: random insertion order yields sorted scans (property)")]
    public async Task Insert_RandomOrder_ShouldScanSorted()
    {
        // Arrange: a deterministic shuffle of distinct random values.
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var random = new Random(20260711);
        var values = new HashSet<long>();
        while (values.Count < 1000)
        {
            values.Add(random.NextInt64(long.MinValue, long.MaxValue));
        }

        var shuffled = values.OrderBy(_ => random.Next()).ToList();

        var transaction = await harness.BeginAsync();
        foreach (long value in shuffled)
        {
            await index.InsertAsync(transaction, IndexKey.FromInt64(value), (ulong)value.GetHashCode());
        }
        await harness.CommitAsync(transaction);

        // Act
        var reader = await harness.BeginAsync();
        var results = await ScanAsync(index, reader, IndexKeyRange.All);

        // Assert: scan order equals numeric order.
        results.Select(x => x.Key).ShouldBe(values.OrderBy(x => x));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - BTree: composite keys from the type system order by significance (property)")]
    public async Task Insert_CompositeKeys_ShouldOrderBySignificance()
    {
        // Arrange: (int32, string) composite keys in random order.
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var pairs = new List<(int Number, string Text)>();
        var random = new Random(42);
        foreach (int number in new[] { 3, 1, 2 })
        {
            foreach (string text in new[] { "zeta", "alpha", "mid" })
            {
                pairs.Add((number, text));
            }
        }
        pairs = pairs.OrderBy(_ => random.Next()).ToList();

        var transaction = await harness.BeginAsync();
        ulong reference = 0;
        foreach (var (number, text) in pairs)
        {
            var writer = new DatabaseKeyWriter();
            writer.AppendInt32(number).AppendString(text, Collation.Binary);
            await index.InsertAsync(transaction, IndexKey.From(writer), reference++);
        }
        await harness.CommitAsync(transaction);

        // Act
        var reader = await harness.BeginAsync();
        var keys = new List<(int, string)>();
        await using var cursor = index.OpenCursor(reader, IndexKeyRange.All);
        while (await cursor.MoveNextAsync())
        {
            var keyReader = new DatabaseKeyReader(cursor.CurrentKey.Encoded.Span);
            keys.Add((keyReader.ReadInt32(), keyReader.ReadString(out _)));
        }

        // Assert
        keys.ShouldBe(pairs.OrderBy(p => p.Number).ThenBy(p => p.Text, StringComparer.Ordinal).ToList());
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - MVCC: uncommitted entries stay invisible to other snapshots")]
    public async Task Insert_Uncommitted_ShouldBeInvisibleToOthers()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, IndexKey.FromInt64(7), 700);

        // Act: another transaction and the writer itself.
        var other = await harness.BeginAsync();
        var otherSees = await ScanAsync(index, other, IndexKeyRange.All);
        var writerSees = await ScanAsync(index, writer, IndexKeyRange.All);

        // Assert
        otherSees.ShouldBeEmpty();
        writerSees.Count.ShouldBe(1);

        // After commit a fresh snapshot sees it; the old one still does not.
        await harness.CommitAsync(writer);
        (await ScanAsync(index, other, IndexKeyRange.All)).ShouldBeEmpty();
        var newcomer = await harness.BeginAsync();
        (await ScanAsync(index, newcomer, IndexKeyRange.All)).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - MVCC: tombstoned entries disappear for new snapshots only")]
    public async Task Delete_Tombstone_ShouldRespectSnapshots()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var setup = await harness.BeginAsync();
        await index.InsertAsync(setup, IndexKey.FromInt64(5), 500);
        await harness.CommitAsync(setup);

        var oldReader = await harness.BeginAsync(); // snapshot before the delete

        var deleter = await harness.BeginAsync();
        await index.DeleteAsync(deleter, IndexKey.FromInt64(5), 500);
        await harness.CommitAsync(deleter);

        // Act / Assert: the old snapshot still sees the entry; a new one does not.
        (await ScanAsync(index, oldReader, IndexKeyRange.All)).Count.ShouldBe(1);
        var newReader = await harness.BeginAsync();
        (await ScanAsync(index, newReader, IndexKeyRange.All)).ShouldBeEmpty();
    }

    /// <summary>
    /// A delete matches the reference's live entry by its stamps, not by the deleter's snapshot.
    /// The deleter here began while the writer was in flight, so its snapshot never sees the
    /// entry, yet the writer is decided by the time it deletes, which is what an engine's write
    /// lock guarantees. A match through the snapshot found nothing and left the entry live: a
    /// unique index then refused every later insert of the key (#1370).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - MVCC: a delete tombstones the reference's live entry even when its snapshot does not see the writer (#1370)")]
    public async Task Delete_EntryWrittenAfterTheDeletersSnapshot_ShouldTombstoneTheLiveEntry()
    {
        // Arrange: the writer commits after the deleter's snapshot and before its delete.
        var (harness, index) = await CreateIndexAsync(unique: true);
        await using var harnessLifetime = harness;
        var writer = await harness.BeginAsync();
        await index.InsertAsync(writer, IndexKey.FromInt64(5), 500);
        var deleter = await harness.BeginAsync();
        await harness.CommitAsync(writer);
        var deleterSees = await ScanAsync(index, deleter, IndexKeyRange.All);

        // Act
        await index.DeleteAsync(deleter, IndexKey.FromInt64(5), 500);
        await harness.CommitAsync(deleter);
        var afterDelete = await ScanAsync(index, await harness.BeginAsync(), IndexKeyRange.All);
        var inserter = await harness.BeginAsync();
        await index.InsertAsync(inserter, IndexKey.FromInt64(5), 600);
        await harness.CommitAsync(inserter);

        // Assert: the deleter never saw the entry, but tombstoned it; the key is free again.
        deleterSees.ShouldBeEmpty();
        afterDelete.ShouldBeEmpty();
        (await ScanAsync(index, await harness.BeginAsync(), IndexKeyRange.All)).ShouldBe(new[] { (5L, 600UL) });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Unique: duplicate visible key is rejected; delete frees it")]
    public async Task InsertUnique_DuplicateKey_ShouldThrowUntilDeleted()
    {
        // Arrange
        var (harness, index) = await CreateIndexAsync(unique: true);
        await using var harnessLifetime = harness;

        var first = await harness.BeginAsync();
        await index.InsertAsync(first, IndexKey.FromInt64(1), 100);
        await harness.CommitAsync(first);

        // Act / Assert: a duplicate is rejected.
        var second = await harness.BeginAsync();
        await Should.ThrowAsync<IndexUniqueViolationException>(
            async () => await index.InsertAsync(second, IndexKey.FromInt64(1), 200));
        await harness.RollbackAsync(second);

        // Delete the key, then re-insert successfully.
        var third = await harness.BeginAsync();
        await index.DeleteAsync(third, IndexKey.FromInt64(1), 100);
        await index.InsertAsync(third, IndexKey.FromInt64(1), 300);
        await harness.CommitAsync(third);

        var reader = await harness.BeginAsync();
        (await ScanAsync(index, reader, IndexKeyRange.All)).ShouldBe(new[] { (1L, 300UL) });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Unique: concurrent writers serialize through the lock manager")]
    public async Task InsertUnique_ConcurrentWriters_ShouldSerializeThroughLockManager()
    {
        // Arrange: the first writer holds the key lock (uncommitted).
        var (harness, index) = await CreateIndexAsync(unique: true);
        await using var harnessLifetime = harness;

        var first = await harness.BeginAsync();
        await index.InsertAsync(first, IndexKey.FromInt64(9), 900);

        // Act: the second writer blocks on the key lock rather than racing.
        var second = await harness.BeginAsync();
        var blocked = index.InsertAsync(second, IndexKey.FromInt64(9), 901).AsTask();
        await Task.Delay(100);
        blocked.IsCompleted.ShouldBeFalse();

        // Commit the first: the second acquires the lock, then sees the committed
        // duplicate and fails cleanly.
        await harness.CommitAsync(first);

        await Should.ThrowAsync<IndexUniqueViolationException>(async () => await blocked.WaitAsync(TimeSpan.FromSeconds(5)));
        await harness.RollbackAsync(second);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Recovery: crash mid-split reverts to a consistent tree")]
    public async Task Recovery_CrashMidSplit_ShouldRevertToConsistentTree()
    {
        // Arrange: committed baseline entries, then an uncommitted burst that forces
        // splits, stolen to disk, then a crash.
        var data = new CrashSimulationStream(writeThrough: true);
        var journal = new CrashSimulationStream(writeThrough: false);
        var harness = new IndexTestHarness(data, journal);

        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_crash"));
        for (long i = 0; i < 100; i++)
        {
            await index.InsertAsync(setup, IndexKey.FromInt64(i), (ulong)i);
        }
        await harness.CommitAsync(setup);

        var registrations = harness.IndexManager.ExportRegistrations();

        // The doomed transaction: enough inserts to split leaves (and likely the root).
        var doomed = await harness.BeginAsync();
        for (long i = 1000; i < 1600; i++)
        {
            await index.InsertAsync(doomed, IndexKey.FromInt64(i), (ulong)i);
        }

        harness.Storage.PageManager.FlushAll(); // steal everything mid-transaction

        byte[] crashedData = data.CaptureDurable();
        byte[] crashedJournal = journal.CaptureDurable();

        // Act: reopen from the crash and re-attach from the catalog's registrations.
        await using var recovered = IndexTestHarness.Reopen(crashedData, crashedJournal, registrations);
        recovered.IndexManager.TryGetIndex(1, "ix_crash", out var recoveredIndex).ShouldBeTrue();

        var reader = await recovered.BeginAsync();
        var results = await ScanAsync(recoveredIndex, reader, IndexKeyRange.All);

        // Assert: exactly the committed baseline, in order — the mid-split state is gone.
        results.Count.ShouldBe(100);
        results.Select(x => x.Key).ShouldBe(Enumerable.Range(0, 100).Select(i => (long)i));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Recovery: committed splits survive a restart")]
    public async Task Recovery_CommittedSplits_ShouldSurviveRestart()
    {
        // Arrange
        var data = new CrashSimulationStream(writeThrough: false);
        var journal = new CrashSimulationStream(writeThrough: false);
        var harness = new IndexTestHarness(data, journal);

        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_restart"));
        for (long i = 0; i < 800; i++)
        {
            await index.InsertAsync(setup, IndexKey.FromInt64(i), (ulong)i);
        }
        await harness.CommitAsync(setup);

        var registrations = harness.IndexManager.ExportRegistrations();

        // Crash WITHOUT any page flush: only the WAL is durable.
        byte[] crashedData = data.CaptureDurable();
        byte[] crashedJournal = journal.CaptureDurable();

        // Act
        await using var recovered = IndexTestHarness.Reopen(crashedData, crashedJournal, registrations);
        recovered.IndexManager.TryGetIndex(1, "ix_restart", out var recoveredIndex).ShouldBeTrue();

        var reader = await recovered.BeginAsync();
        var results = await ScanAsync(recoveredIndex, reader, IndexKeyRange.All);

        // Assert: redo rebuilt every split page from the journal.
        results.Count.ShouldBe(800);
        results.Select(x => x.Key).ShouldBe(Enumerable.Range(0, 800).Select(i => (long)i));
    }

    /// <summary>
    /// A 508-byte key: a 500-byte constant prefix, then the order-preserving value. About
    /// fifteen entries fit on a leaf, and since adjacent keys first differ past the
    /// prefix, suffix truncation keeps separators over 500 bytes long: about fifteen fit
    /// on an internal node too, so a few thousand inserts grow the tree several levels.
    /// </summary>
    private static IndexKey WideKey(long value)
    {
        var bytes = new byte[508];
        bytes.AsSpan(0, 500).Fill(0x2E);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(500), (ulong)value ^ 0x8000_0000_0000_0000UL);
        return new IndexKey(bytes);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Recovery: a rolled-back root split leaves the root in place and the tree usable")]
    public async Task Rollback_RootSplits_ShouldKeepRootPageAndTree()
    {
        // Arrange: a committed single-leaf tree.
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;
        var registry = harness.IndexManager;

        var setup = await harness.BeginAsync();
        for (long i = 0; i < 10; i++)
        {
            await index.InsertAsync(setup, WideKey(i), (ulong)i);
        }
        await harness.CommitAsync(setup);
        long root = registry.ExportRegistrations().Single().RootPageId;

        // Act: a transaction grows the tree three levels — the root splits as a leaf
        // and again as an internal node — then rolls back physically.
        var doomed = await harness.BeginAsync();
        for (long i = 100; i < 3_100; i++)
        {
            await index.InsertAsync(doomed, WideKey(i), (ulong)i);
        }
        await harness.RollbackAsync(doomed);

        // Assert: the committed tree is intact, and it keeps growing normally.
        var reader = await harness.BeginAsync();
        (await ScanAsync(index, reader, IndexKeyRange.All)).Select(x => x.Reference).ShouldBe(Enumerable.Range(0, 10).Select(i => (ulong)i));

        var writer = await harness.BeginAsync();
        for (long i = 10; i < 3_000; i++)
        {
            await index.InsertAsync(writer, WideKey(i), (ulong)i);
        }
        await harness.CommitAsync(writer);

        var after = await harness.BeginAsync();
        (await ScanAsync(index, after, IndexKeyRange.All)).Select(x => x.Reference).ShouldBe(Enumerable.Range(0, 3_000).Select(i => (ulong)i));
        registry.ExportRegistrations().Single().RootPageId.ShouldBe(root);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Recovery: committed root splits survive a restart from registrations exported before them")]
    public async Task Recovery_RootSplitsAfterLastExport_ShouldSurviveRestart()
    {
        // Arrange: the catalog exports the registration while the tree is one leaf;
        // the same committed transaction then splits the root repeatedly with no
        // further export — a crash before the catalog's next persistence point.
        // (The writes ride the first transaction because the reopened harness
        // restarts its in-memory sequence space, and its first reader, sequence 1,
        // sees sequence 1's writes as its own.)
        var data = new CrashSimulationStream(writeThrough: false);
        var journal = new CrashSimulationStream(writeThrough: false);
        var harness = new IndexTestHarness(data, journal);

        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("ix_root"));
        var registrations = harness.IndexManager.ExportRegistrations();

        for (long i = 0; i < 2_000; i++)
        {
            await index.InsertAsync(setup, WideKey(i), (ulong)i);
        }
        await harness.CommitAsync(setup);

        byte[] crashedData = data.CaptureDurable();
        byte[] crashedJournal = journal.CaptureDurable();

        // Act
        await using var recovered = IndexTestHarness.Reopen(crashedData, crashedJournal, registrations);
        recovered.IndexManager.TryGetIndex(1, "ix_root", out var recoveredIndex).ShouldBeTrue();

        // Assert: the registered root still routes every lookup — a full scan, a
        // point seek, and a range seek deep in the tree's right half…
        var reader = await recovered.BeginAsync();
        (await ScanAsync(recoveredIndex, reader, IndexKeyRange.All)).Select(x => x.Reference)
            .ShouldBe(Enumerable.Range(0, 2_000).Select(i => (ulong)i));
        (await ScanAsync(recoveredIndex, reader, new IndexKeyRange(WideKey(1_234), WideKey(1_234), true, true)))
            .Select(x => x.Reference).ShouldBe(new[] { 1_234UL });
        (await ScanAsync(recoveredIndex, reader, new IndexKeyRange(WideKey(1_500), WideKey(1_510), true, false)))
            .Select(x => x.Reference).ShouldBe(Enumerable.Range(1_500, 10).Select(i => (ulong)i));
        await recovered.RollbackAsync(reader);

        // …and new keys at both ends land in order.
        var writer = await recovered.BeginAsync();
        await recoveredIndex.InsertAsync(writer, WideKey(5_000), 5_000);
        await recoveredIndex.InsertAsync(writer, WideKey(-1), 9_999);
        await recovered.CommitAsync(writer);

        var after = await recovered.BeginAsync();
        var keys = (await ScanAsync(recoveredIndex, after, IndexKeyRange.All)).Select(x => x.Key).ToList();
        keys.Count.ShouldBe(2_002);
        keys.ShouldBe(keys.Order().ToList());
    }

    // Offsets from BTreeNode's documented body layout, page format 4 (kind at 3, entry
    // count at 4, directory at 32; an internal entry is [u16 keyLen | tiebreaker << 14]
    // [key][tiebreaker attributes][i64 child]). The corruption test below writes a
    // node directly, which needs exactly these.
    private const int nodeKindOffset = 3;
    private const int nodeCountOffset = 4;
    private const int nodeDirectoryOffset = 32;
    private const byte internalNodeKind = 2;

    /// <summary>
    /// Overwrites the key bytes of the only separator of the internal node on
    /// <paramref name="pageId"/> with the same number of leading bytes of
    /// <paramref name="replacement"/>, committed in its own bracket. The separator
    /// must keep no tiebreaker (its neighbours' keys differ), so its key bytes alone
    /// decide its order.
    /// </summary>
    private static void OverwriteOnlySeparator(Storage.Storage storage, long pageId, IndexKey replacement)
    {
        using var bracket = storage.BeginTransaction();
        using (var handle = storage.OpenPageForWrite(bracket, pageId))
        {
            var body = handle.Page.AsBodySpan();
            body[nodeKindOffset].ShouldBe(internalNodeKind);
            BinaryPrimitives.ReadUInt16LittleEndian(body[nodeCountOffset..]).ShouldBe((ushort)1);

            int entry = BinaryPrimitives.ReadUInt16LittleEndian(body[nodeDirectoryOffset..]);
            int field = BinaryPrimitives.ReadUInt16LittleEndian(body[entry..]);
            (field >> 14).ShouldBe(0, "the separator keeps no tiebreaker");
            int length = field & 0x3FFF;
            length.ShouldBeLessThanOrEqualTo(replacement.Length);
            replacement.Encoded.Span[..length].CopyTo(body[(entry + 2)..]);
            handle.MarkDirty();
        }

        bracket.Commit();
    }

    private static int NodeEntryCount(Storage.Storage storage, long pageId)
    {
        using var handle = storage.PageManager.GetPage(pageId);
        return BinaryPrimitives.ReadUInt16LittleEndian(handle.Page.AsBodySpan()[nodeCountOffset..]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Splits: a separator that would misorder its parent fails the insert, and rollback discards the half-done split")]
    public async Task Split_SeparatorMisorderingParent_ShouldThrowAndRollBack()
    {
        // Arrange: twenty wide keys split the root once. Fill the right leaf
        // before corrupting its separator, independently of the split policy:
        // its next split must promote an existing key below the corrupted fence.
        var (harness, index) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var setup = await harness.BeginAsync();
        for (long i = 0; i < 20; i++)
        {
            await index.InsertAsync(setup, WideKey(i * 100), (ulong)i);
        }
        long root = harness.IndexManager.ExportRegistrations().Single().RootPageId;
        int entries = 20 + 15 - BTreeShape.Read(harness.Storage, root).LeafCounts[^1];
        for (long i = 20; i < entries; i++)
        {
            await index.InsertAsync(setup, WideKey(i * 100), (ulong)i);
        }
        BTreeShape.Read(harness.Storage, root).LeafCounts[^1].ShouldBe(15);
        await harness.CommitAsync(setup);

        // The defect this guards against, simulated: the separator now sorts above
        // every key of the child to its right. Keys past it route to that child, and
        // the child's next split promotes one of its own keys, which sorts below the
        // separator it would be placed after.
        OverwriteOnlySeparator(harness.Storage, root, WideKey(5_000));

        // Act
        var writer = await harness.BeginAsync();
        var failure = await Should.ThrowAsync<IndexException>(async () =>
        {
            for (long value = 5_001; value < 5_100; value++)
            {
                await index.InsertAsync(writer, WideKey(value), (ulong)value);
            }
        });
        await harness.RollbackAsync(writer);

        // Assert: the split failed in this build configuration rather than writing
        // the separator, and the rollback took back the leaf it had already split.
        failure.ShouldBeOfType<IndexException>().Message.ShouldContain("misorder");
        NodeEntryCount(harness.Storage, root).ShouldBe(1);

        var reader = await harness.BeginAsync();
        (await ScanAsync(index, reader, IndexKeyRange.All)).Select(x => x.Key)
            .ShouldBe(Enumerable.Range(0, entries).Select(i => i * 100L));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Manager: duplicate names rejected, drop removes, registry exports")]
    public async Task IndexManager_Lifecycle_ShouldEnforceDirectoryRules()
    {
        // Arrange
        var (harness, _) = await CreateIndexAsync();
        await using var harnessLifetime = harness;

        var transaction = await harness.BeginAsync();

        // Act / Assert
        await Should.ThrowAsync<IndexException>(async () =>
            await harness.IndexManager.CreateIndexAsync(transaction, 1, new IndexDefinition("ix_test")));

        harness.IndexManager.TryGetIndex(1, "ix_test", out var found).ShouldBeTrue();
        found.Name.ShouldBe("ix_test");
        harness.IndexManager.GetIndexes(1).Count.ShouldBe(1);

        harness.IndexManager.ExportRegistrations().Count.ShouldBe(1);

        await harness.IndexManager.DropIndexAsync(transaction, 1, "ix_test");
        harness.IndexManager.TryGetIndex(1, "ix_test", out var afterDrop).ShouldBeFalse();
        await Should.ThrowAsync<IndexException>(async () =>
            await harness.IndexManager.DropIndexAsync(transaction, 1, "ix_test"));

        await harness.RollbackAsync(transaction);
    }
}
