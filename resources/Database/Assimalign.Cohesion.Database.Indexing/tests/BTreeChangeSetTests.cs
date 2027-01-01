using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreeChangeSetTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A physical mapping has writer zero")]
    public async Task ApplyAsync_PhysicalMapping_ShouldDistinguishZeroWriterFromMiss()
    {
        Unsafe.SizeOf<BTreeChangeSet.Change>().ShouldBe(40);
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 0);
        var key = IndexKey.FromInt64(2);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await tree.InsertVersionAsync(bracket, key, 1, default, default);
            bracket.Commit();
        }
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        int first = changes.AddDelete(key.Encoded.Span, 1);
        int second = changes.AddDelete(key.Encoded.Span, 1);
        await tree.ApplyAsync(writer, changes, 0, 1);
        changes.GetDeletedVersion(first).ShouldBe(new BTreeEntryVersion(default, 0));
        changes.GetDeletedVersion(second).ShouldBeNull();
        await harness.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A set owns its input until clear")]
    public async Task ApplyAsync_ReusedSet_ShouldCopyInputsAndResetResults()
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("copies"));
        var changes = new BTreeChangeSet();
        var payload = new byte[BTreeIndex.MaxPayloadLength(BTreeIndex.MaxKeyLength)];
        var key = new byte[BTreeIndex.MaxKeyLength];
        Should.Throw<IndexException>(() => changes.AddInsert(new byte[key.Length + 1], 1, 0));
        Should.Throw<IndexException>(() =>
            changes.AddInsert(key, 1, 0, new byte[payload.Length + 1]));
        changes.Count.ShouldBe(0);
        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        changes.AddInsert(key, ulong.MaxValue, uint.MaxValue, payload).ShouldBe(0);
        key[0] = 1;
        payload[^1] = 1;
        changes.AddInsert(key, 0, 0, payload).ShouldBe(1);
        key[0] = 2;
        payload[^1] = 2;
        long bytes = changes.AllocatedBytes;
        bytes.ShouldBeGreaterThanOrEqualTo(2L * (key.Length + payload.Length));

        // Ordered input needs no sort buffer. Both maximum entries fit a single leaf.
        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        changes.AllocatedBytes.ShouldBe(bytes);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.ShouldBe([2]);
        var first = new byte[key.Length];
        tree.TryReadLive(first, ulong.MaxValue, out var old).ShouldBeTrue();
        old.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, uint.MaxValue));
        old.Payload.ToArray().ShouldBe(new byte[payload.Length]);
        key[0] = 1;
        tree.TryReadLive(key, 0, out var second).ShouldBeTrue();
        second.Payload.Span[^1].ShouldBe((byte)1);

        changes.Clear();
        changes.AddDelete(key, 0);
        key[0] = 9;
        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        changes.GetDeletedVersion(0).ShouldBe(second.Version);
        changes.Clear();
        changes.Count.ShouldBe(0);
        changes.AllocatedBytes.ShouldBe(bytes);
        Should.Throw<ArgumentOutOfRangeException>(() => changes.GetKey(0));
        Should.Throw<ArgumentOutOfRangeException>(() => changes.GetEntryReference(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => changes.GetDeletedVersion(0));
        changes.AddDelete(key, 0);
        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        changes.GetDeletedVersion(0).ShouldBeNull();
        await harness.CommitAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Deletes see only the input state")]
    public async Task ApplyAsync_Replacement_ShouldReportVersionsInInputOrder()
    {
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1,
            new("versions", IsUnique: true));
        await tree.InsertAsync(seed, IndexKey.FromInt64(1), 1, 8, default);
        await tree.InsertAsync(seed, IndexKey.FromInt64(3), 3, 2, default);
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        changes.AddInsert(IndexKey.FromInt64(1).Encoded.Span, 1, 9);
        changes.AddInsert(IndexKey.FromInt64(2).Encoded.Span, 2, 0);
        int high = changes.AddDelete(IndexKey.FromInt64(3).Encoded.Span, 3);
        int missing = changes.AddDelete(IndexKey.FromInt64(2).Encoded.Span, 2);
        int low = changes.AddDelete(IndexKey.FromInt64(1).Encoded.Span, 1);
        int again = changes.AddDelete(IndexKey.FromInt64(1).Encoded.Span, 1);

        await tree.ApplyAsync(writer, changes, 0, int.MaxValue, writer.Snapshot);

        changes.GetDeletedVersion(high).ShouldBe(new BTreeEntryVersion(seed.Sequence, 2));
        changes.GetDeletedVersion(missing).ShouldBeNull();
        changes.GetDeletedVersion(low).ShouldBe(new BTreeEntryVersion(seed.Sequence, 8));
        changes.GetDeletedVersion(again).ShouldBeNull();
        tree.TryReadLive(changes.GetKey(low).Encoded.Span, 1, out var live).ShouldBeTrue();
        live.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 9));
        tree.TryReadLive(changes.GetKey(missing).Encoded.Span, 2, out _).ShouldBeTrue();
        await harness.CommitAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A delete walks earlier leaves")]
    public async Task ApplyAsync_LiveVersionBeforeDeadSteps_ShouldFindItsExactIdentity()
    {
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("steps"));
        var key = IndexKey.FromInt64(1);
        var payload = new byte[BTreeIndex.MaxPayloadLength(key.Length)];
        for (uint i = 0; i < 14; i++)
        {
            await tree.InsertVersionAsync(harness.GetStorageTransaction(setup), key, ulong.MaxValue,
                setup.Sequence, i == 1 ? default : new(100), i, payload);
        }
        await harness.CommitAsync(setup);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        changes.AddDelete(key.Encoded.Span, ulong.MaxValue);
        changes.AddInsert(key.Encoded.Span, ulong.MaxValue, 7, payload);

        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);

        changes.GetDeletedVersion(0).ShouldBe(new BTreeEntryVersion(setup.Sequence, 1));
        tree.TryReadLive(key.Encoded.Span, ulong.MaxValue, out var current).ShouldBeTrue();
        current.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 7));
        await harness.RollbackAsync(writer);
        tree.TryReadLive(key.Encoded.Span, ulong.MaxValue, out var prior).ShouldBeTrue();
        prior.Version.ShouldBe(new BTreeEntryVersion(setup.Sequence, 1));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Replacement crosses a leaf fence")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_InsertLeftOfPendingDelete_ShouldMarkOnlyTheOldVersion(bool unique)
    {
        // In a unique tree the key changes hands across the fence. In an ordinary
        // tree the new writer sorts before dead versions of the same reference.
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1,
            new("replace", IsUnique: unique));
        var key = IndexKey.FromInt64(1);
        var pad = new byte[1650];
        ulong live = unique ? 16UL : 1UL;
        for (ulong i = 1; i <= 16; i++)
        {
            var creator = i == live ? setup.Sequence : new TransactionSequence(100 + i);
            await tree.InsertVersionAsync(harness.GetStorageTransaction(setup), key,
                unique ? i : 1UL, creator, i == live ? default : new(200), pad);
        }
        await harness.CommitAsync(setup);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        changes.AddInsert(key.Encoded.Span, 1, 7);
        changes.AddDelete(key.Encoded.Span, live);

        await tree.ApplyAsync(writer, changes, 0, int.MaxValue, writer.Snapshot);

        changes.GetDeletedVersion(1).ShouldBe(new BTreeEntryVersion(setup.Sequence, 0));
        tree.TryReadLive(key.Encoded.Span, 1, out var current).ShouldBeTrue();
        current.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 7));
        BTreeEntries.Read(harness, tree).Count(e => e.Deleter == 0).ShouldBe(1);
        await harness.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Unique refusals span leaves")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ApplyAsync_UniqueRun_ShouldCheckEitherEdgeAndNameTheConflict(
        bool insertRight, bool hidden)
    {
        // Four retained versions per leaf, with enough room to insert another short entry.
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("run", IsUnique: true));
        var key = IndexKey.FromInt64(7);
        ulong live = insertRight ? 1UL : 24UL;
        byte[] payload = new byte[1650];
        for (ulong i = 1; i <= 24; i++)
        {
            var creator = i == live ? seed.Sequence : new TransactionSequence(100);
            await tree.InsertVersionAsync(harness.GetStorageTransaction(seed), key, i,
                creator, i == live ? default : new(101), payload);
        }
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        var deleter = TransactionSequence.None;
        if (hidden)
        {
            var other = await harness.BeginAsync();
            (await tree.DeleteAsync(other, key, live)).ShouldNotBeNull();
            await harness.CommitAsync(other);
            deleter = other.Sequence;
        }
        var before = BTreeEntries.Read(harness, tree);
        var changes = new BTreeChangeSet();
        changes.AddInsert(key.Encoded.Span, insertRight ? ulong.MaxValue : 0, 3);

        var error = await Should.ThrowAsync<IndexUniqueViolationException>(async () =>
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue, writer.Snapshot));

        error.Key.ShouldBe(key);
        error.Deleter.ShouldBe(deleter);
        await harness.RollbackAsync(writer);
        BTreeEntries.Read(harness, tree).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A unique insert prunes its safe run")]
    public async Task ApplyAsync_UniqueKey_ShouldKeepVersionsAtTheBound()
    {
        await using var harness = new IndexTestHarness(pruneBound: () => new(12));
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1,
            new("prune", IsUnique: true));
        var key = IndexKey.FromInt64(5);
        var bracket = harness.GetStorageTransaction(seed);
        await tree.InsertVersionAsync(bracket, IndexKey.FromInt64(4), 1, new(1), default);
        await tree.InsertVersionAsync(bracket, key, 2, new(7), new(11));
        await tree.InsertVersionAsync(bracket, key, 3, new(8), new(12));
        await tree.InsertVersionAsync(bracket, IndexKey.FromInt64(6), 4, new(1), default);
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        changes.AddInsert(key.Encoded.Span, 5, 0);

        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        await harness.CommitAsync(writer);

        BTreeEntries.Read(harness, tree).Select(e => e.Reference).ShouldBe([1UL, 3, 5, 4]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - The first duplicate is in key order")]
    public async Task ApplyAsync_TwoNewDuplicates_ShouldReportFirstRefusalAndRollBack()
    {
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 3, unique: true);
        var before = BTreeEntries.Read(harness, tree);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        var first = BTreePruneQueueTests.Key(4);
        var later = BTreePruneQueueTests.Key(5);
        changes.AddInsert(later.Encoded.Span, 8, 1);
        changes.AddInsert(later.Encoded.Span, 9, 2);
        changes.AddInsert(first.Encoded.Span, 7, 4);
        changes.AddInsert(BTreePruneQueueTests.Key(3).Encoded.Span, 4, 0);
        changes.AddInsert(first.Encoded.Span, 6, 3);
        changes.AddDelete(BTreePruneQueueTests.Key(1).Encoded.Span, 2);

        var error = await Should.ThrowAsync<IndexUniqueViolationException>(async () =>
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue));

        error.Key.ShouldBe(first);
        error.Deleter.ShouldBe(TransactionSequence.None);
        tree.TryReadLive(BTreePruneQueueTests.Key(3).Encoded.Span, 4, out _).ShouldBeTrue();
        await harness.RollbackAsync(writer);
        BTreeEntries.Read(harness, tree).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - One leaf names a hidden conflict")]
    public async Task ApplyAsync_KeyDeletedAfterTheSnapshot_ShouldNameTheDeleter()
    {
        // The keys on both sides keep the whole run of the refused key inside the leaf.
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("leaf", IsUnique: true));
        for (long i = 1; i <= 5; i++) { await tree.InsertAsync(seed, IndexKey.FromInt64(i), (ulong)i); }
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        var other = await harness.BeginAsync();
        var key = IndexKey.FromInt64(3);
        (await tree.DeleteAsync(other, key, 3)).ShouldNotBeNull();
        await harness.CommitAsync(other);
        var before = BTreeEntries.Read(harness, tree);
        var changes = new BTreeChangeSet();
        changes.AddInsert(key.Encoded.Span, 9, 0);

        var error = await Should.ThrowAsync<IndexUniqueViolationException>(async () =>
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue, writer.Snapshot));

        error.Key.ShouldBe(key);
        error.Deleter.ShouldBe(other.Sequence);
        await harness.RollbackAsync(writer);
        BTreeEntries.Read(harness, tree).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A set refuses an entry that exists")]
    public async Task ApplyAsync_SameEntryAgain_ShouldRefuseAndRollBack()
    {
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("again"));
        await tree.InsertAsync(seed, IndexKey.FromInt64(1), 1);
        await harness.CommitAsync(seed);
        var before = BTreeEntries.Read(harness, tree);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        changes.AddInsert(IndexKey.FromInt64(2).Encoded.Span, 2, 4);
        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);

        var error = await Should.ThrowAsync<IndexException>(async () =>
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue));

        error.ShouldNotBeOfType<IndexUniqueViolationException>();
        BTreeEntries.Read(harness, tree).Count.ShouldBe(2);
        await harness.RollbackAsync(writer);
        BTreeEntries.Read(harness, tree).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Keys of any length reach their leaves")]
    public async Task ApplyAsync_KeysOfEveryLength_ShouldEachBeFound()
    {
        // The first eight bytes of a key are compared as one number, also when it has fewer.
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("lengths"));
        var random = new Random(71);
        var changes = new BTreeChangeSet();
        var keys = new List<byte[]>();

        for (int round = 0; round < 3; round++)
        {
            changes.Clear();
            for (int i = 0; i < 1_000; i++)
            {
                var key = new byte[random.Next(12)];
                random.NextBytes(key);
                changes.AddInsert(key, (ulong)keys.Count, 0);
                keys.Add(key);
            }
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        }

        var entries = BTreeEntries.Read(harness, tree);
        entries.Select(entry => (entry.Key, entry.Reference)).ShouldBe(keys
            .Select((key, number) => (Key: Convert.ToHexString(key), Reference: (ulong)number))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal).ThenBy(entry => entry.Reference));
        for (int number = 0; number < keys.Count; number++)
        {
            tree.TryReadLive(keys[number], (ulong)number, out _).ShouldBeTrue();
        }
        await harness.CommitAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A change added after a look at the order joins it")]
    public void NumberAt_LaterChange_ShouldJoinTheOrder()
    {
        var changes = new BTreeChangeSet();
        changes.AddInsert([3], 1, 0);
        changes.AddInsert([2], 1, 0);
        Enumerable.Range(0, 2).Select(changes.NumberAt).ShouldBe([1, 0]);

        changes.AddInsert([1], 1, 0);
        changes.AddDelete([4], 1);

        Enumerable.Range(0, 4).Select(changes.NumberAt).ShouldBe([2, 1, 0, 3]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - A failed key wait writes no page")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_LaterKeyBlocked_ShouldLockInOrderBeforeOpeningAnyPage(bool cycle)
    {
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 0, unique: true);
        var holder = await harness.BeginAsync();
        var writer = await harness.BeginAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var low = IndexKey.FromInt64(-1);
        var high = IndexKey.FromInt64(9);
        await harness.LockManager.AcquireAsync(holder.Sequence,
            LockResource.Entry(1, high.Hash()), LockMode.Exclusive);
        var changes = new BTreeChangeSet();
        changes.AddInsert(high.Encoded.Span, 2, 0);
        changes.AddInsert(low.Encoded.Span, 1, 0);
        var locks = harness.LockManager;
        var other = LockResource.Entry(1, IndexKey.FromInt64(11).Hash());
        Task? wait = null;
        if (cycle)
        {
            await locks.AcquireAsync(writer.Sequence, other, LockMode.Exclusive);
            wait = locks.AcquireAsync(holder.Sequence, other, LockMode.Exclusive,
                stop.Token).AsTask();
            wait.IsCompleted.ShouldBeFalse();
        }

        int pins = 0;
        Pinned(harness.Storage) = _ => pins++;
        try
        {
            var apply = tree.ApplyAsync(writer, changes, 0, int.MaxValue,
                cancellationToken: stop.Token).AsTask();
            if (cycle)
            {
                await Should.ThrowAsync<TransactionDeadlockException>(() => apply);
            }
            else
            {
                apply.IsCompleted.ShouldBeFalse();
                stop.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(() => apply);
            }
        }
        finally { Pinned(harness.Storage) = null; }

        pins.ShouldBe(0);
        BTreeEntries.Read(harness, tree).ShouldBeEmpty();
        locks.TryAcquire(holder.Sequence, LockResource.Entry(1, low.Hash()), LockMode.Exclusive)
            .ShouldBeFalse();
        await harness.RollbackAsync(writer);
        if (wait is not null) { await wait; }
        await harness.RollbackAsync(holder);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Equal keys share each leaf visit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_EqualKeys_ShouldDescendAndPinOncePerLeaf(bool byStep)
    {
        // Four even identities on each leaf leave room for all four odd identities.
        // Synthetic steps expose even a full identity separator to the batch.
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("ties"));
        var key = IndexKey.FromInt64(1);
        var changes = new BTreeChangeSet();
        byte[] pad = new byte[1650];
        for (uint i = 0; i < 80; i += 2)
        {
            await tree.InsertAsync(writer, key, byStep ? 1U : i, byStep ? i : 0, pad);
            changes.AddInsert(key.Encoded.Span, byStep ? 1U : i + 1, byStep ? i + 1 : 0);
        }
        int descents = 0, pins = 0;
        try
        {
            BTreeIndex.DescentStarted = () => descents++;
            Pinned(harness.Storage) = _ => pins++;
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        }
        finally
        {
            BTreeIndex.DescentStarted = null;
            Pinned(harness.Storage) = null;
        }

        descents.ShouldBe(10);
        pins.ShouldBe(10);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts
            .ShouldBe(Enumerable.Repeat(8, 10));
        await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
        for (uint i = 0; i < 80; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(byStep ? 1UL : i);
            cursor.CurrentVersion.Step.ShouldBe(byStep ? i : 0);
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();
        await harness.CommitAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Each dead leaf reaches the queue")]
    public async Task ApplyAsync_ThreeLevels_ShouldUseAncestorFenceAndQueueEveryLeaf()
    {
        ulong bound = 0;
        await using var harness = new IndexTestHarness(pruneBound: () => new(bound), queue: true);
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 144);
        var shape = BTreePruneQueueTests.Shape(harness, tree);
        shape.Height.ShouldBe(3);
        var changes = new BTreeChangeSet();
        for (int i = 143; i >= 0; i--)
        {
            changes.AddDelete(BTreePruneQueueTests.Key(i).Encoded.Span, (ulong)i + 1);
        }
        int wakes = 0;
        var queue = harness.Queue!;
        queue.Filled = () => wakes++;
        var writer = await harness.BeginAsync();

        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        await harness.CommitAsync(writer);

        for (int i = 0; i < changes.Count; i++)
        {
            changes.GetDeletedVersion(i).ShouldNotBeNull();
        }
        queue.Count.ShouldBe(shape.LeafCounts.Count);
        wakes.ShouldBe(1);
        queue.HasWork.ShouldBeFalse();
        bound = writer.Sequence.Value + 1;
        queue.Run().ShouldBeGreaterThan(0);
        BTreePruneQueueTests.Shape(harness, tree).LeafCounts.ShouldBe([0]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A backward delete fills the queue")]
    public async Task ApplyAsync_BackwardDeleteAtThreshold_ShouldQueueThePreviousLeaf()
    {
        // A full leaf holds 224 entries of 36 bytes. AfterReference(223) descends right
        // to the separator at 224. The last delete makes the preceding leaf a quarter dead.
        await using var harness = new IndexTestHarness(pruneBound: () => new(1), queue: true);
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("boundary"));
        var key = IndexKey.FromInt64(1);
        for (ulong i = 0; i <= 224; i++) { await tree.InsertAsync(setup, key, i); }
        await harness.CommitAsync(setup);
        BTreePruneQueueTests.Shape(harness, tree).LeafCounts.ShouldBe([224, 1]);
        var changes = new BTreeChangeSet();
        for (ulong i = 0; i < 55; i++) { changes.AddDelete(key.Encoded.Span, i); }
        int last = changes.AddDelete(key.Encoded.Span, 223);

        var writer = await harness.BeginAsync();
        await tree.ApplyAsync(writer, changes, 0, int.MaxValue);
        await harness.CommitAsync(writer);

        changes.GetDeletedVersion(last).ShouldNotBeNull();
        harness.Queue!.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Cancellation between leaf visits")]
    public async Task ApplyAsync_CanceledBetweenLeaves_ShouldRollBackOnlyTheAppliedPrefix()
    {
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 32);
        var before = BTreeEntries.Read(harness, tree);
        int first = BTreePruneQueueTests.Shape(harness, tree).LeafCounts[0];
        var writer = await harness.BeginAsync();
        using var source = new CancellationTokenSource();
        var changes = new BTreeChangeSet { BetweenLeaves = source.Cancel };
        for (int i = 0; i < 32; i++)
        {
            changes.AddDelete(BTreePruneQueueTests.Key(i).Encoded.Span, (ulong)i + 1);
        }

        var failure = await Should.ThrowAsync<OperationCanceledException>(async () =>
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue,
                cancellationToken: source.Token));

        failure.CancellationToken.ShouldBe(source.Token);
        BTreeEntries.Read(harness, tree).Count(e => e.Deleter != 0).ShouldBe(first);
        await harness.RollbackAsync(writer);
        BTreeEntries.Read(harness, tree).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Cursors and writers between leaves")]
    public async Task ApplyAsync_ConcurrentSplitAndUnlink_ShouldResumeFromTheRoot()
    {
        // An earlier delete makes the third leaf reclaimable. The new writer is about
        // to visit the second leaf when another bracket splits it into the freed space.
        const int count = 4096;
        ulong bound = 0;
        await using var harness = new IndexTestHarness(pruneBound: () => new(bound), queue: true);
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("concurrent"));
        var changes = new BTreeChangeSet();
        for (int i = 0; i < count; i++)
        {
            var key = IndexKey.FromInt64(i);
            await tree.InsertAsync(setup, key, (ulong)i);
            changes.AddDelete(key.Encoded.Span, (ulong)i);
        }
        await harness.CommitAsync(setup);
        var shape = BTreePruneQueueTests.Shape(harness, tree);
        int start = shape.LeafCounts[0] + shape.LeafCounts[1];
        var deleted = Enumerable.Range(start, shape.LeafCounts[2]).ToArray();
        var prior = await harness.BeginAsync();
        foreach (int i in deleted)
        {
            await tree.DeleteAsync(prior, IndexKey.FromInt64(i), (ulong)i);
        }
        await harness.CommitAsync(prior);
        bound = prior.Sequence.Value + 1;
        var reader = await harness.Manager.BeginAsync();
        var expected = Enumerable.Range(0, count).Except(deleted).Select(i => (ulong)i).ToArray();
        var writer = await harness.BeginAsync();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(20);
        changes.BetweenLeaves = () =>
        {
            if (paused.TrySetResult()) { resume.Wait(timeout).ShouldBeTrue(); }
        };

        var apply = DedicatedTestTask.Run(async () =>
            await tree.ApplyAsync(writer, changes, 0, int.MaxValue));
        try
        {
            await paused.Task.WaitAsync(timeout);
            var readers = new[] { ReadAsync(false), ReadAsync(true) };
            harness.Queue!.Run().ShouldBeGreaterThan(0);
            BTreePruneQueueTests.Shape(harness, tree).PageCount.ShouldBe(shape.PageCount - 1);
            var split = await harness.BeginAsync();
            await tree.InsertAsync(split, IndexKey.FromInt64(start - 2), count);
            await harness.CommitAsync(split);
            BTreePruneQueueTests.Shape(harness, tree).PageCount.ShouldBe(shape.PageCount);
            await Task.WhenAll(readers).WaitAsync(timeout);
        }
        finally
        {
            resume.Set();
            await apply.WaitAsync(timeout);
        }
        await harness.CommitAsync(writer);
        await harness.Manager.CommitAsync(reader);

        for (int i = 0; i < count; i++)
        {
            changes.GetDeletedVersion(i).HasValue
                .ShouldBe(i < start || i >= start + deleted.Length);
        }
        BTreePruneQueueTests.Shape(harness, tree);
        BTreeEntries.Read(harness, tree).Where(e => e.Deleter == 0)
            .Select(e => e.Reference).ShouldBe([(ulong)count]);

        Task ReadAsync(bool reverse) => DedicatedTestTask.Run(async () =>
        {
            await using var cursor = tree.OpenCursor(reader, IndexKeyRange.All, reverse);
            var seen = new List<ulong>();
            while (await cursor.MoveNextAsync()) { seen.Add(cursor.CurrentEntryReference); }
            seen.ShouldBe(reverse ? expected.Reverse() : expected);
        });
    }

#if !DEBUG
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Reused sets bound allocation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_ReusedSet_ShouldAllocateUnderOneHundredBytesPerChange(bool delete)
    {
        // Arrange a warm set and a separate physical bracket for each range.
        const int count = 65_536;
        // Evicting dirty pages can grow the data stream even during ApplyAsync.
        // Reserve both simulated files before measuring, as in the split test.
        await using var harness = new IndexTestHarness(
            new SimulatedDurableFileHandle(new MemoryStream(8 << 20)),
            new SimulatedDurableFileHandle(new MemoryStream(16 << 20)));
        var seed = await harness.BeginAsync();
        var bracket = harness.GetStorageTransaction(seed);
        var manager = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = harness.Storage,
            TransactionSource = _ => bracket
        });
        var tree = await manager.CreateIndexAsync(seed, 1, new("allocations"));
        await harness.CommitAsync(seed);
        var keys = Enumerable.Range(0, count).Select(i => IndexKey.FromInt64(i)).ToArray();
        if (delete)
        {
            foreach (var _ in tree.BulkBuild(keys.Select((key, i) =>
                new BTreeBuildEntry(key, (ulong)i, new(seed.Sequence, 0))))) { }
        }
        var order = Enumerable.Range(0, count).ToArray();
        new Random(455).Shuffle(order);
        var changes = new BTreeChangeSet();
        var writer = await harness.Manager.BeginAsync();
        Fill();
        bracket = harness.Storage.BeginTransaction();
        await tree.ApplyAsync(writer, changes, 0, 1024);
        bracket.Rollback();

        // Measure collection, sorting, bracket creation and application. Each commit
        // is outside the measurement so that it only prepares the next range.
        long start = GC.GetAllocatedBytesForCurrentThread();
        Fill();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        int position = 0;
        while (position < count)
        {
            start = GC.GetAllocatedBytesForCurrentThread();
            bracket = harness.Storage.BeginTransaction();
            var apply = tree.ApplyAsync(writer, changes, position, 1024);
            if (!apply.IsCompleted) { throw new InvalidOperationException(); }
            position = await apply;
            bytes += GC.GetAllocatedBytesForCurrentThread() - start;
            bracket.Commit(awaitDurability: false);
        }
        await harness.Manager.CommitAsync(writer);

        bytes.ShouldBeLessThan(count * 100L);

        void Fill()
        {
            changes.Clear();
            foreach (int i in order)
            {
                if (delete) { changes.AddDelete(keys[i].Encoded.Span, (ulong)i); }
                else { changes.AddInsert(keys[i].Encoded.Span, (ulong)i, 0); }
            }
        }
    }
#endif

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "PagePinnedForWrite")]
    private static extern ref Action<PageId>? Pinned(Storage.Storage storage);
}
