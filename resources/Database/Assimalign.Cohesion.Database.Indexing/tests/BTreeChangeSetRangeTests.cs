using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreeChangeSetRangeTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - A range ends after a replacement")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_CutThroughReplacement_ShouldStopAtNextGroup(bool unique)
    {
        // A unique key changes hands. An ordinary key keeps two separate references.
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1,
            new("groups", IsUnique: unique));
        var key = BTreePruneQueueTests.Key(1);
        var next = unique ? BTreePruneQueueTests.Key(2) : key;
        ulong replacement = unique ? 1UL : 2UL;
        await tree.InsertAsync(seed, key, 2, 7, default);
        await tree.InsertAsync(seed, next, 3, 8, default);
        await harness.CommitAsync(seed);
        var changes = new BTreeChangeSet();
        int last = changes.AddDelete(next.Encoded.Span, 3);
        int old = changes.AddDelete(key.Encoded.Span, 2);
        int later = changes.AddInsert(next.Encoded.Span, 3, 10);
        int first = changes.AddInsert(key.Encoded.Span, replacement, 9);
        Enumerable.Range(0, changes.Count).Select(changes.NumberAt)
            .ShouldBe([first, old, later, last]);
        var writer = await harness.BeginAsync();

        int end = await tree.ApplyAsync(writer, changes, 0, 1);

        end.ShouldBe(2);
        changes.GetDeletedVersion(old).ShouldBe(new BTreeEntryVersion(seed.Sequence, 7));
        changes.GetDeletedVersion(last).ShouldBeNull();
        tree.TryReadLive(key.Encoded.Span, replacement, out var current).ShouldBeTrue();
        current.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 9));
        tree.TryReadLive(next.Encoded.Span, 3, out var untouched).ShouldBeTrue();
        untouched.Version.ShouldBe(new BTreeEntryVersion(seed.Sequence, 8));
        BTreeEntries.Read(harness, tree).Count.ShouldBe(3);
        await harness.CommitAsync(writer);

        writer = await harness.BeginAsync();
        end = await tree.ApplyAsync(writer, changes, end, int.MaxValue);
        end.ShouldBe(changes.Count);
        (await tree.ApplyAsync(writer, changes, end, 1)).ShouldBe(end);
        changes.GetDeletedVersion(last).ShouldBe(new BTreeEntryVersion(seed.Sequence, 8));
        changes.GetDeletedVersion(old).ShouldBe(new BTreeEntryVersion(seed.Sequence, 7));
        tree.TryReadLive(next.Encoded.Span, 3, out var replaced).ShouldBeTrue();
        replaced.Version.ShouldBe(new BTreeEntryVersion(writer.Sequence, 10));
        await harness.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Invalid ranges take no locks")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_InvalidRange_ShouldRejectBeforeChanges(bool unique)
    {
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 1, unique);
        var key = BTreePruneQueueTests.Key(0);
        var changes = new BTreeChangeSet();
        changes.AddDelete(key.Encoded.Span, 1);
        changes.AddInsert(key.Encoded.Span, unique ? 2UL : 1UL, 1);
        var before = BTreeEntries.Read(harness, tree);
        var writer = await harness.BeginAsync();

        await Should.ThrowAsync<ArgumentException>(() =>
            tree.ApplyAsync(writer, changes, 1, 1).AsTask());
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            tree.ApplyAsync(writer, changes, -1, 1).AsTask());
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            tree.ApplyAsync(writer, changes, changes.Count + 1, 1).AsTask());
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            tree.ApplyAsync(writer, changes, 0, 0).AsTask());
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() =>
            tree.ApplyAsync(writer, changes, changes.Count, -1).AsTask());
        Should.Throw<ArgumentOutOfRangeException>(() => changes.NumberAt(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => changes.NumberAt(changes.Count));

        BTreeEntries.Read(harness, tree).ShouldBe(before);
        var probe = await harness.BeginAsync();
        harness.LockManager.TryAcquire(probe.Sequence, LockResource.Entry(1, key.Hash()),
            LockMode.Exclusive).ShouldBeTrue();
        await harness.RollbackAsync(probe);
        await harness.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Only the requested keys are locked")]
    public async Task ApplyAsync_InteriorRange_ShouldLeaveEarlierAndLaterKeysFree()
    {
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 0, unique: true);
        var changes = new BTreeChangeSet();
        foreach (int i in new[] { 4, 2, 1, 3 })
        {
            changes.AddInsert(IndexKey.FromInt64(i).Encoded.Span, (ulong)i, 0);
        }
        var writer = await harness.BeginAsync();
        var probe = await harness.BeginAsync();
        bool Available(int i) => harness.LockManager.TryAcquire(probe.Sequence,
            LockResource.Entry(1, IndexKey.FromInt64(i).Hash()), LockMode.Exclusive);

        (await tree.ApplyAsync(writer, changes, 1, 2)).ShouldBe(3);

        Available(1).ShouldBeTrue();
        Available(2).ShouldBeFalse();
        Available(3).ShouldBeFalse();
        Available(4).ShouldBeTrue();
        BTreeEntries.Read(harness, tree).Select(e => e.Reference).ShouldBe([2UL, 3]);
        await harness.RollbackAsync(probe);
        await harness.CommitAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - The third bracket can be retried")]
    public async Task ApplyAsync_ThirdRangeRefused_ShouldKeepEarlierWorkAndRefreshDeleteResults()
    {
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var bracket = harness.GetStorageTransaction(seed);
        var manager = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = harness.Storage,
            LockManager = harness.LockManager,
            TransactionSource = _ => bracket
        });
        var tree = await manager.CreateIndexAsync(seed, 1, new("retry", IsUnique: true));
        var old = IndexKey.FromInt64(3);
        var conflict = IndexKey.FromInt64(4);
        await tree.InsertAsync(seed, old, 3, 17, default);
        await tree.InsertAsync(seed, conflict, 4);
        await harness.CommitAsync(seed);
        var changes = new BTreeChangeSet();
        changes.AddInsert(conflict.Encoded.Span, 5, 0);
        int delete = changes.AddDelete(old.Encoded.Span, 3);
        changes.AddInsert(IndexKey.FromInt64(2).Encoded.Span, 2, 0);
        changes.AddInsert(IndexKey.FromInt64(1).Encoded.Span, 1, 0);
        var writer = await harness.Manager.BeginAsync();
        int start = 0;
        for (int i = 1; i <= 2; i++)
        {
            bracket = harness.Storage.BeginTransaction();
            start = await tree.ApplyAsync(writer, changes, start, 1);
            start.ShouldBe(i);
            bracket.Commit();
        }
        var before = BTreeEntries.Read(harness, tree);
        before.Select(e => e.Reference).ShouldBe([1UL, 2, 3, 4]);

        bracket = harness.Storage.BeginTransaction();
        var error = await Should.ThrowAsync<IndexUniqueViolationException>(() =>
            tree.ApplyAsync(writer, changes, start, 2).AsTask());
        error.Key.ShouldBe(conflict);
        tree.TryReadLive(old.Encoded.Span, 3, out _).ShouldBeFalse();
        bracket.Rollback();

        BTreeEntries.Read(harness, tree).ShouldBe(before);
        // The same writer holds both key locks. Remove both entries before the retry
        // so that its delete misses the version marked in the failed bracket.
        bracket = harness.Storage.BeginTransaction();
        (await tree.DeleteAsync(writer, old, 3)).ShouldNotBeNull();
        (await tree.DeleteAsync(writer, conflict, 4)).ShouldNotBeNull();
        bracket.Commit();
        bracket = harness.Storage.BeginTransaction();
        (await tree.ApplyAsync(writer, changes, start, 2)).ShouldBe(changes.Count);
        bracket.Commit();
        await harness.Manager.CommitAsync(writer);
        changes.GetDeletedVersion(delete).ShouldBeNull();
        BTreeEntries.Read(harness, tree).Where(e => e.Deleter == 0)
            .Select(e => e.Reference).ShouldBe([1UL, 2, 5]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A canceled range keeps its prefix")]
    public async Task ApplyAsync_SecondRangeCanceled_ShouldKeepFirstBracketOnly()
    {
        await using var harness = new IndexTestHarness();
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 32);
        using var cancel = new CancellationTokenSource();
        var changes = new BTreeChangeSet { BetweenLeaves = cancel.Cancel };
        for (int i = 31; i >= 0; i--)
        {
            changes.AddDelete(BTreePruneQueueTests.Key(i).Encoded.Span, (ulong)i + 1);
        }
        var first = await harness.BeginAsync();
        int start = await tree.ApplyAsync(first, changes, 0, 1);
        await harness.CommitAsync(first);
        var before = BTreeEntries.Read(harness, tree);
        before.Count(e => e.Deleter != 0).ShouldBe(1);
        var second = await harness.BeginAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            tree.ApplyAsync(second, changes, start, changes.Count,
                cancellationToken: cancel.Token).AsTask());

        BTreeEntries.Read(harness, tree).Count(e => e.Deleter == second.Sequence.Value)
            .ShouldBeGreaterThan(0);
        await harness.RollbackAsync(second);
        BTreeEntries.Read(harness, tree).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A range descends the changed tree")]
    public async Task ApplyAsync_LeavesSplitAndPrunedBetweenCalls_ShouldResumeFromRoot()
    {
        ulong bound = 0;
        await using var harness = new IndexTestHarness(pruneBound: () => new(bound), queue: true);
        var tree = await BTreePruneQueueTests.CreateAsync(harness, 1);
        var changes = new BTreeChangeSet();
        changes.AddInsert(BTreePruneQueueTests.Key(1).Encoded.Span, 2, 0);
        for (int i = 2; i < 64; i += 2)
        {
            changes.AddInsert(BTreePruneQueueTests.Key(i).Encoded.Span, (ulong)i + 1, 0);
        }
        var first = await harness.BeginAsync();
        int start = await tree.ApplyAsync(first, changes, 0, 1);
        await harness.CommitAsync(first);
        BTreePruneQueueTests.Shape(harness, tree).Height.ShouldBe(1);

        // Fill the new leaves with odd keys, then free the second leaf entirely.
        var other = await harness.BeginAsync();
        for (int i = 3; i < 64; i += 2)
        {
            await tree.InsertAsync(other, BTreePruneQueueTests.Key(i), (ulong)i + 1);
        }
        await harness.CommitAsync(other);
        var split = BTreePruneQueueTests.Shape(harness, tree);
        split.Height.ShouldBe(2);
        var removed = BTreeEntries.Read(harness, tree).Skip(split.LeafCounts[0])
            .Take(split.LeafCounts[1]).Select(e => (int)e.Reference - 1).ToArray();
        await BTreePruneQueueTests.DeleteAsync(harness, tree, removed);
        bound = ulong.MaxValue;
        harness.Queue!.Run().ShouldBeGreaterThan(0);
        BTreePruneQueueTests.Shape(harness, tree).PageCount.ShouldBe(split.PageCount - 1);
        bound = 0;

        var second = await harness.BeginAsync();
        (await tree.ApplyAsync(second, changes, start, changes.Count)).ShouldBe(changes.Count);
        await harness.CommitAsync(second);

        BTreePruneQueueTests.Shape(harness, tree);
        BTreeEntries.Read(harness, tree).Select(e => e.Reference)
            .ShouldBe(Enumerable.Range(0, 64).Except(removed).Select(i => (ulong)i + 1));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Delete steps never affect ordering")]
    public async Task NumberAt_ResortedAfterDeletes_ShouldKeepEqualDeletesInInputOrder()
    {
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("steps"));
        var key = IndexKey.FromInt64(2);
        await tree.InsertAsync(seed, key, 2, 17, default);
        await harness.CommitAsync(seed);
        var writer = await harness.BeginAsync();
        var changes = new BTreeChangeSet();
        int first = changes.AddDelete(key.Encoded.Span, 2);
        int again = changes.AddDelete(key.Encoded.Span, 2);
        await tree.ApplyAsync(writer, changes, 0, changes.Count);
        await harness.CommitAsync(writer);
        changes.GetDeletedVersion(first).ShouldBe(new BTreeEntryVersion(seed.Sequence, 17));
        changes.GetDeletedVersion(again).ShouldBeNull();

        // The application is complete. Appending a smaller key forces another sort.
        int low = changes.AddDelete(IndexKey.FromInt64(1).Encoded.Span, 1);

        Enumerable.Range(0, changes.Count).Select(changes.NumberAt)
            .ShouldBe([low, first, again]);
    }
}
