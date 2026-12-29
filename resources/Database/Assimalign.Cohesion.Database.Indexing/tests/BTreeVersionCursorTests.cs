using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreeVersionCursorTests
{
    private readonly record struct Stored(IndexKey Key, ulong Reference, BTreeEntryVersion Version,
        TransactionSequence Deleter, byte[] Payload);

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Stored versions include pending undo and running writers")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenVersionCursor_MixedTransactions_ShouldReturnEveryStamp(bool reverse)
    {
        await using var harness = new IndexTestHarness();
        var seed = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(seed, 1, new("stamps"));
        var a = IndexKey.FromInt64(1);
        var b = IndexKey.FromInt64(2);
        var c = IndexKey.FromInt64(3);
        await tree.InsertAsync(seed, a, 1);
        await tree.ReplaceAsync(seed, a, 1, 1, new byte[] { 11 });
        await tree.InsertAsync(seed, b, 0, new byte[] { 20 });
        await tree.InsertAsync(seed, b, ulong.MaxValue);
        await harness.CommitAsync(seed);

        // Leave the aborted transaction's physical effect for an explicit erase below.
        var aborted = await harness.BeginAsync();
        await tree.InsertAsync(aborted, c, 4, new byte[] { 34 });
        await harness.LogicalRollbackAsync(aborted, _ => Task.CompletedTask);
        aborted.State.ShouldBe(TransactionState.RolledBack);

        var running = await harness.BeginAsync();
        await tree.ReplaceAsync(running, b, 0, 0, ReadOnlyMemory<byte>.Empty);
        await tree.ReplaceAsync(running, b, 0, 1, new byte[] { 21 });
        await tree.DeleteAsync(running, b, 0);
        await tree.InsertAsync(running, c, 5);

        var written = seed.Sequence;
        var active = running.Sequence;
        Stored[] expected =
        [
            new(a, 1, new(written, 0), written, []),
            new(a, 1, new(written, 1), default, [11]),
            new(b, 0, new(written, 0), active, [20]),
            new(b, 0, new(active, 0), active, []),
            new(b, 0, new(active, 1), active, [21]),
            new(b, ulong.MaxValue, new(written, 0), default, []),
            new(c, 4, new(aborted.Sequence, 0), default, [34]),
            new(c, 5, new(active, 0), default, []),
        ];
        await CheckAsync(tree, IndexKeyRange.All, reverse, expected);
        await harness.RollbackAsync(running);
        using var undo = harness.Storage.BeginTransaction();
        await tree.EraseAsync(undo, c, 4, new(aborted.Sequence, 0));
        undo.Commit();
        await CheckAsync(tree, new(c, c, true, true), reverse, []);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Key bounds include or exclude the complete run of steps")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenVersionCursor_EqualBounds_ShouldIncludeAllStepsOrNone(bool reverse)
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("bounds"));
        var key = IndexKey.FromInt64(2);
        var prior = IndexKey.FromInt64(1);
        var next = IndexKey.FromInt64(3);
        await tree.InsertAsync(writer, prior, 1);
        var run = new List<Stored>();
        for (uint step = 0; step < 300; step++)
        {
            byte[] payload = step % 2 == 0 ? [] : new byte[98];
            if (payload.Length > 0) { payload[0] = (byte)step; }
            var entry = new Stored(key, 2, new(writer.Sequence, step),
                step == 299 ? default : writer.Sequence, payload);
            run.Add(entry);
            await tree.InsertVersionAsync(harness.GetStorageTransaction(writer), key, 2,
                writer.Sequence, entry.Deleter, step, payload);
        }
        await tree.InsertAsync(writer, next, 3);
        await harness.CommitAsync(writer);
        BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts.Count.ShouldBeGreaterThan(2);

        await CheckAsync(tree, new(key, key, true, true), reverse, run);
        await CheckAsync(tree, new(prior, next, false, false), reverse, run);
        await CheckAsync(tree, new(key, key, true, false), reverse, []);
        await CheckAsync(tree, new(key, key, false, true), reverse, []);
        await CheckAsync(tree, new(null, key, true, false), reverse,
            [new(prior, 1, new(writer.Sequence, 0), default, [])]);
        await CheckAsync(tree, new(key, null, false), reverse,
            [new(next, 3, new(writer.Sequence, 0), default, [])]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - A split and edits on both sides resume strictly by step")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveNextAsync_ErasedPositionAndSplit_ShouldResumeInTheSameWriter(bool reverse)
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("resume"));
        var bracket = harness.GetStorageTransaction(writer);
        var key = IndexKey.FromInt64(1);
        var stamp = writer.Sequence;
        var bytes = new byte[1008];
        async Task AddAsync(uint step)
        {
            bytes[0] = (byte)step;
            await tree.InsertVersionAsync(bracket, key, 1, stamp,
                step == 70 ? default : stamp, step, bytes);
        }
        for (uint step = 10; step <= 70; step += 10) { await AddAsync(step); }
        BTreeShape.Read(harness.Storage, tree.RootPageId).Height.ShouldBe(1);

        await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All, reverse);
        cursor.BatchSizeOverride = 3;
        for (uint i = 0; i < 3; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentVersion.Step.ShouldBe(reverse ? 70 - i * 10 : 10 + i * 10);
        }
        uint at = reverse ? 50U : 30U;
        cursor.Continuation!.Value.Step.ShouldBe(at);
        var retained = cursor.CurrentPayload;

        // The eighth entry splits this leaf. Remove the position and both its neighbours.
        await AddAsync(at - 5);
        await AddAsync(at + 5);
        BTreeShape.Read(harness.Storage, tree.RootPageId).Height.ShouldBe(2);
        foreach (uint step in new[] { at - 10, at, at + 10 })
        {
            await tree.EraseAsync(bracket, key, 1, new(stamp, step));
        }
        cursor.CurrentVersion.ShouldBe(new BTreeEntryVersion(stamp, at));
        cursor.CurrentDeleter.ShouldBe(stamp);
        uint[] remaining = reverse ? [45, 30, 20, 10] : [35, 50, 60, 70];
        foreach (uint step in remaining)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentVersion.ShouldBe(new BTreeEntryVersion(stamp, step));
            cursor.CurrentDeleter.ShouldBe(step == 70 ? TransactionSequence.None : stamp);
            cursor.CurrentPayload.Span[0].ShouldBe((byte)step);
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse();
        retained.Span[0].ShouldBe((byte)at);
        await harness.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Empty roots and chains of empty leaves terminate")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenVersionCursor_EmptyLeaves_ShouldCrossEachStepFenceOnce(bool reverse)
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("empty"));
        await CheckAsync(tree, IndexKeyRange.All, reverse, []);
        var bracket = harness.GetStorageTransaction(writer);
        var key = IndexKey.FromInt64(0);
        var payload = new byte[1008];
        for (uint step = 0; step < 40; step++)
        {
            await tree.InsertVersionAsync(bracket, key, 0, writer.Sequence, writer.Sequence,
                step, payload);
        }
        for (uint step = 0; step < 40; step++)
        {
            await tree.EraseAsync(bracket, key, 0, new(writer.Sequence, step));
        }
        await harness.CommitAsync(writer);
        var leaves = BTreeShape.Read(harness.Storage, tree.RootPageId).LeafCounts;
        leaves.Count.ShouldBeGreaterThan(2);
        leaves.ShouldAllBe(count => count == 0);

        await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All, reverse);
        int holds = 0;
        uint prior = reverse ? uint.MaxValue : 0;
        cursor.BatchRead = () =>
        {
            (++holds).ShouldBeLessThanOrEqualTo(leaves.Count);
            if (cursor.Boundary is not { } fence) { return; }
            if (reverse) { fence.Step.ShouldBeLessThan(prior); }
            else { fence.Step.ShouldBeGreaterThan(prior); }
            prior = fence.Step;
        };
        (await cursor.MoveNextAsync()).ShouldBeFalse();
        holds.ShouldBe(leaves.Count);
        cursor.EntriesExamined.ShouldBe(0);
        cursor.Completed.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Snapshot cursors never expose a deleter")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrentDeleter_SnapshotCursor_ShouldRefuseEvenWithVersions(bool versions)
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("snapshot"));
        await tree.InsertAsync(writer, IndexKey.FromInt64(1), 1);
        await using var cursor = tree.OpenCursor(writer, IndexKeyRange.All, versions: versions);
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => cursor.CurrentDeleter);
        await harness.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Stored version cursors observe cancellation and disposal")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveNextAsync_CanceledWithBufferedVersions_ShouldDispose(bool cancelOpening)
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("cancel"));
        for (int i = 1; i <= 4; i++)
        {
            await tree.InsertAsync(writer, IndexKey.FromInt64(i), (ulong)i);
        }
        await harness.CommitAsync(writer);
        using var opening = new CancellationTokenSource();
        using var moving = new CancellationTokenSource();
        var cursor = tree.OpenVersionCursor(IndexKeyRange.All, cancellationToken: opening.Token);
        Should.Throw<InvalidOperationException>(() => cursor.CurrentDeleter);
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Count.ShouldBe(3);
        var stop = cancelOpening ? opening : moving;
        stop.Cancel();
        var error = await Should.ThrowAsync<OperationCanceledException>(
            async () => await cursor.MoveNextAsync(moving.Token));
        error.CancellationToken.ShouldBe(stop.Token);
        Should.Throw<OperationCanceledException>(
            () => tree.OpenVersionCursor(IndexKeyRange.All, cancellationToken: stop.Token));
        Should.Throw<ObjectDisposedException>(() => cursor.CurrentDeleter);
        await cursor.DisposeAsync();

        var early = tree.OpenVersionCursor(IndexKeyRange.All);
        (await early.MoveNextAsync()).ShouldBeTrue();
        await early.DisposeAsync();
        Should.Throw<ObjectDisposedException>(() => early.CurrentVersion);
        Should.Throw<ObjectDisposedException>(() => early.CurrentDeleter);
        await Should.ThrowAsync<ObjectDisposedException>(async () => await early.MoveNextAsync());
    }

#if !DEBUG
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Stored stamps reuse the first batch's arrays")]
    public async Task OpenVersionCursor_ResidentLeaf_ShouldReuseStampArrays()
    {
        await using var harness = new IndexTestHarness();
        var writer = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(writer, 1, new("allocation"));
        var key = IndexKey.FromInt64(1);
        var payload = new byte[98];
        await tree.InsertAsync(writer, key, 1, payload);
        await tree.ReplaceAsync(writer, key, 1, 1, payload);
        await harness.CommitAsync(writer);

        long open = long.MaxValue, probe = long.MaxValue, refill = long.MaxValue;
        for (int round = 0; round <= 3; round++)
        {
            long start = GC.GetAllocatedBytesForCurrentThread();
            await using var cursor = tree.OpenVersionCursor(IndexKeyRange.All);
            long first = GC.GetAllocatedBytesForCurrentThread();
            bool found = await cursor.MoveNextAsync();
            long second = GC.GetAllocatedBytesForCurrentThread();
            bool more = await cursor.MoveNextAsync();
            long end = GC.GetAllocatedBytesForCurrentThread();
            found.ShouldBeTrue();
            more.ShouldBeTrue();
            cursor.CurrentDeleter.ShouldBe(TransactionSequence.None);
            if (round == 0) { continue; }
            open = Math.Min(open, first - start);
            probe = Math.Min(probe, second - first);
            refill = Math.Min(refill, end - second);
        }
        open.ShouldBe(200);
        // One handle and one array of key and payload bytes on each move.
        refill.ShouldBe(48 + 136);
        // The first move also creates the entry, version and deleter arrays.
        probe.ShouldBe(refill + 48 + 40 + 32);
    }
#endif

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Random stored versions agree with a sorted list")]
    [InlineData(6419)]
    [InlineData(6420)]
    public async Task OpenVersionCursor_ShuffledHistories_ShouldMatchSortedList(int seed)
    {
        await using var harness = new IndexTestHarness();
        var setup = await harness.BeginAsync();
        var tree = await harness.IndexManager.CreateIndexAsync(setup, 1, new("oracle"));
        var random = new Random(seed);
        IndexKey[] keys =
        [
            new(Array.Empty<byte>()), new(new byte[] { 0 }), new(new byte[] { 0, 0 }),
            new(new byte[] { 0, 1 }), IndexKey.FromInt64(-1), IndexKey.FromInt64(0),
            IndexKey.FromInt64(1), new(new byte[] { 255 }),
        ];
        var entries = new List<Stored>();
        foreach (var key in keys)
        {
            foreach (ulong reference in new[] { 0UL, 1UL, ulong.MaxValue })
            {
                foreach (ulong writer in new[] { 1UL, 2UL, ulong.MaxValue })
                {
                    int count = random.Next(2, 19);
                    for (uint i = 0; i < count; i++)
                    {
                        uint step = i == count - 1 ? uint.MaxValue : i;
                        var end = i + 1 < count ? new TransactionSequence(writer)
                            : writer == ulong.MaxValue ? default : new(writer + 1);
                        byte[] payload = new byte[random.Next(4) switch
                        {
                            0 => 0, 1 => 1, 2 => 1008, _ => random.Next(2, 129),
                        }];
                        random.NextBytes(payload);
                        entries.Add(new(key, reference, new(new(writer), step), end, payload));
                    }
                }
            }
        }
        var shuffled = entries.ToArray();
        random.Shuffle(shuffled);
        foreach (var entry in shuffled)
        {
            await tree.InsertVersionAsync(harness.GetStorageTransaction(setup), entry.Key,
                entry.Reference, entry.Version.Writer, entry.Deleter, entry.Version.Step,
                entry.Payload);
        }
        await harness.CommitAsync(setup);

        var sorted = entries.OrderBy(e => e.Key).ThenBy(e => e.Reference)
            .ThenBy(e => e.Version.Writer.Value).ThenBy(e => e.Version.Step).ToList();
        for (int i = 0; i < 24; i++)
        {
            int low = random.Next(keys.Length);
            int high = random.Next(low, keys.Length);
            var range = new IndexKeyRange(i % 3 == 0 ? null : keys[low],
                i % 4 == 0 ? null : keys[high], random.Next(2) == 0, random.Next(2) == 0);
            var expected = sorted.Where(e =>
                (range.Start is not { } a || e.Key.CompareTo(a) > 0 ||
                    range.IsStartInclusive && e.Key.Equals(a)) &&
                (range.End is not { } b || e.Key.CompareTo(b) < 0 ||
                    range.IsEndInclusive && e.Key.Equals(b)));
            foreach (bool reverse in new[] { false, true })
            {
                await CheckAsync(tree, range, reverse, expected, $"seed {seed}, range {i}");
            }
        }
    }

    private static async Task CheckAsync(BTreeIndex tree, IndexKeyRange range, bool reverse,
        IEnumerable<Stored> expected, string? context = null)
    {
        await using var cursor = tree.OpenVersionCursor(range, reverse);
        cursor.PagesVisited.ShouldBe(0);
        int count = 0;
        foreach (var entry in reverse ? expected.Reverse() : expected)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue(context);
            cursor.CurrentKey.ShouldBe(entry.Key, context);
            cursor.CurrentEntryReference.ShouldBe(entry.Reference, context);
            cursor.CurrentVersion.ShouldBe(entry.Version, context);
            cursor.CurrentDeleter.ShouldBe(entry.Deleter, context);
            cursor.CurrentPayload.Span.SequenceEqual(entry.Payload).ShouldBeTrue(context);
            count++;
        }
        (await cursor.MoveNextAsync()).ShouldBeFalse(context);
        cursor.EntriesExamined.ShouldBe(count, context);
        Should.Throw<InvalidOperationException>(() => cursor.CurrentDeleter);
    }
}
