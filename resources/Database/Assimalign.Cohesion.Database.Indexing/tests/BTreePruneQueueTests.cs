using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class BTreePruneQueueTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Scattered tombstones queue a leaf at one quarter")]
    public async Task DeleteAsync_ScatteredEntries_ShouldQueueAtQuarterAndSignalOnce()
    {
        // Arrange
        ulong bound = 1;
        await using var harness = new IndexTestHarness(pruneBound: () => new(bound), queue: true);
        var index = await CreateAsync(harness, 8);
        int wakes = 0;
        var queue = harness.Queue!;
        queue.Filled = () => wakes++;

        // Act
        await DeleteAsync(harness, index, [2, 4]);
        queue.Count.ShouldBe(0);
        await DeleteAsync(harness, index, [0]);
        queue.Count.ShouldBe(1);
        await DeleteAsync(harness, index, [1, 3, 5, 6, 7]);

        // Assert
        wakes.ShouldBe(1);
        queue.HasWork.ShouldBeFalse();
        queue.Run().ShouldBe(0);
        bound = ulong.MaxValue;
        queue.Run().ShouldBe(1);
        Shape(harness, index).LeafCounts.ShouldBe([0]);
        queue.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A pinned head admits older leaves behind it up to capacity")]
    public async Task Run_PinnedHead_ShouldReachOlderEntriesAndBoundCapacity()
    {
        // Arrange
        await using var harness = Harness();
        var queue = BTreePruneQueue.Create(harness.Storage, () => new(2), (_, _) => null);
        var position = new BTreeEntryOrder.Separator([1], BTreeTiebreaker.Entry, 1, 1);
        queue.Add(1, "tree", 1, position, 2);
        queue.Add(1, "tree", 1, position, 1);
        queue.Count.ShouldBe(1);
        for (int i = 2; i < 5000; i++)
        {
            queue.Add(1, "tree", i, position, 1);
        }

        // Act
        queue.Count.ShouldBe(4096);
        queue.HasWork.ShouldBeTrue();
        int visited = queue.Run();

        // Assert
        visited.ShouldBe(0);
        queue.Count.ShouldBe(4096 - 16 * 16);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A held leaf waits without another wake")]
    public async Task Run_HeldPage_ShouldWaitWithoutAnotherSignal()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 1);
        var queue = harness.Queue!;
        await DeleteAsync(harness, index, [0]);
        int wakes = 0;
        queue.Filled = () => wakes++;

        // Act
        using (var transaction = harness.Storage.BeginTransaction())
        {
            index.Latch.EnterWrite();
            try
            {
                using var handle = harness.Storage.OpenPageForWrite(transaction, index.RootPageId, index.Latch);
                handle.MarkDirty();
            }
            finally { index.Latch.ExitWrite(); }
            queue.Run().ShouldBe(0);
            transaction.Rollback();
        }

        // Assert
        queue.Count.ShouldBe(1);
        wakes.ShouldBe(0);
        queue.Run().ShouldBe(1);
        Shape(harness, index).LeafCounts.Single().ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A checkpoint pause keeps a queued leaf")]
    public async Task Run_PausedGate_ShouldPreservePosition()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 1);
        await DeleteAsync(harness, index, [0]);
        var gate = TransactionCheckpointInterlock.ForStorage(harness.Storage);
        harness.Storage.CheckpointJournalSize = 1;
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();

        // Act
        int visited = harness.Queue!.Run();
        gate.JournalSizeLimit = 0;

        // Assert
        visited.ShouldBe(0);
        harness.Queue.Count.ShouldBe(1);
        harness.Queue.Run().ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Cancellation before admission preserves the queue")]
    public async Task Run_CanceledBeforeAdmission_ShouldKeepQueue()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 1);
        await DeleteAsync(harness, index, [0]);
        var token = new CancellationToken(true);

        // Act
        var failure = Should.Throw<OperationCanceledException>(() => harness.Queue!.Run(token));

        // Assert
        failure.CancellationToken.ShouldBe(token);
        harness.Queue!.HasWork.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A dropped tree discards the hint")]
    public async Task Run_DroppedTree_ShouldDiscardHint()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 1);
        await DeleteAsync(harness, index, [0]);
        var drop = await harness.BeginAsync();
        await harness.IndexManager.DropIndexAsync(drop, 1, "tree");
        await harness.CommitAsync(drop);

        // Act
        int visited = harness.Queue!.Run();

        // Assert
        visited.ShouldBe(0);
        harness.Queue.Count.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A failed unlink restores the neighbors and parent")]
    public async Task Run_UnlinkFailsAfterNeighborWrite_ShouldRestoreTreeAndDiscardHint()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 32);
        var before = Shape(harness, index);
        int start = before.LeafCounts[0];
        await DeleteAsync(harness, index, Enumerable.Range(start, before.LeafCounts[1]));
        int writes = 0;
        Pinned(harness.Storage) = _ =>
        {
            if (++writes == 3) { throw new IOException("second neighbor"); }
        };

        // Act
        try
        {
            Should.Throw<IOException>(() => harness.Queue!.Run()).Message.ShouldBe("second neighbor");
        }
        finally { Pinned(harness.Storage) = null; }

        // Assert
        harness.Queue!.Count.ShouldBe(0);
        Shape(harness, index).LeafCounts.ShouldBe(before.LeafCounts);
        (await harness.IndexManager.PruneAsync(new(ulong.MaxValue))).ShouldBe(before.LeafCounts[1]);
        Shape(harness, index).PageCount.ShouldBe(before.PageCount - 1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Empty leaves and ancestors leave a three-level tree")]
    public async Task Run_ThreeLevels_ShouldUnlinkBothEndsMiddleAndEmptyParents()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 144);
        var before = Shape(harness, index);
        before.Height.ShouldBe(3);
        int middle = before.LeafCounts.Count / 2;
        var leaves = new[] { 0, middle, before.LeafCounts.Count - 1 };
        var selected = leaves.SelectMany(i => Enumerable.Range(before.LeafCounts.Take(i).Sum(), before.LeafCounts[i])).ToHashSet();

        // Act
        await DeleteAsync(harness, index, selected);
        harness.Queue!.Run();
        var after = Shape(harness, index);
        await DeleteAsync(harness, index, Enumerable.Range(0, 144).Except(selected));
        harness.Queue.Run();

        // Assert
        after.LeafCounts.ShouldBe(before.LeafCounts.Where((_, i) => !leaves.Contains(i)));
        var empty = Shape(harness, index);
        empty.LeafCounts.ShouldBe([0]);
        empty.Height.ShouldBe(3);
        empty.PageCount.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Both cursor directions resume across unlinked leaves")]
    public async Task MoveNextAsync_OpenCursors_ShouldResumeAcrossUnlinkedRanges()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 80);
        await DeleteAsync(harness, index, Enumerable.Range(1, 78));
        var reader = await harness.BeginAsync();
        await using var forward = index.OpenCursor(reader.Snapshot, IndexKeyRange.All, false);
        await using var reverse = index.OpenCursor(reader.Snapshot, IndexKeyRange.All, true);
        forward.BatchSizeOverride = reverse.BatchSizeOverride = 1;
        (await forward.MoveNextAsync()).ShouldBeTrue();
        (await reverse.MoveNextAsync()).ShouldBeTrue();
        forward.CurrentEntryReference.ShouldBe(1UL);
        reverse.CurrentEntryReference.ShouldBe(80UL);

        // Act
        harness.Queue!.Run();

        // Assert
        Shape(harness, index).LeafCounts.Count.ShouldBe(2);
        (await forward.MoveNextAsync()).ShouldBeTrue();
        forward.CurrentEntryReference.ShouldBe(80UL);
        (await reverse.MoveNextAsync()).ShouldBeTrue();
        reverse.CurrentEntryReference.ShouldBe(1UL);
        (await forward.MoveNextAsync()).ShouldBeFalse();
        (await reverse.MoveNextAsync()).ShouldBeFalse();
        await harness.RollbackAsync(reader);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - A full leaf admits an insert without losing pinned history")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InsertAsync_FullLeaf_ShouldReclaimEligibleEntriesOnly(bool unique)
    {
        // Arrange
        ulong bound = 1;
        await using var harness = new IndexTestHarness(pruneBound: () => new(bound), queue: true);
        var index = await CreateAsync(harness, 8, unique);
        await DeleteAsync(harness, index, [0, 1, 2]);
        var snapshot = await harness.Manager.BeginAsync();
        bound = snapshot.Sequence.Value;
        await DeleteAsync(harness, index, [3, 4, 5, 6, 7]);

        // Act
        var insert = await harness.BeginAsync();
        await index.InsertAsync(insert, Key(unique ? 8 : 7), 20);
        await harness.CommitAsync(insert);

        // Assert
        Shape(harness, index).LeafCounts.ShouldBe([6]);
        var seen = new List<ulong>();
        await using var cursor = index.OpenCursor(snapshot.Snapshot, IndexKeyRange.All, false);
        while (await cursor.MoveNextAsync()) { seen.Add(cursor.CurrentEntryReference); }
        seen.ShouldBe([4UL, 5UL, 6UL, 7UL, 8UL]);
        await harness.Manager.CommitAsync(snapshot);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - The parent reuses the space of removed separators")]
    public async Task InsertAsync_PackedParent_ShouldReuseSeparatorSpaceWithoutGrowing()
    {
        // Arrange
        await using var harness = Harness();
        var index = await CreateAsync(harness, 48);

        // Act
        for (int round = 0; round < 4; round++)
        {
            var shape = Shape(harness, index);
            await DeleteAsync(harness, index, Enumerable.Range(round * 48, 48 - shape.LeafCounts[^1]));
            harness.Queue!.Run();
            await DeleteAsync(harness, index, Enumerable.Range((round + 1) * 48 - shape.LeafCounts[^1], shape.LeafCounts[^1]));
            harness.Queue.Run();
            await InsertAsync(harness, index, (round + 1) * 48, 48);
        }

        // Assert
        Shape(harness, index).Height.ShouldBe(2);
        await using var cursor = index.OpenCursor(new TransactionSnapshot(new(100), default, new(100), []), IndexKeyRange.All);
        for (ulong i = 193; i <= 240; i++)
        {
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(i);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "PagePinnedForWrite")]
    private static extern ref Action<PageId>? Pinned(Storage.Storage storage);

    private static IndexTestHarness Harness() => new(pruneBound: () => new(ulong.MaxValue), queue: true);

    internal static BTreeShape Shape(IndexTestHarness harness, BTreeIndex index)
    {
        var shape = BTreeShape.Read(harness.Storage, index.RootPageId);
        harness.Storage.GetOwnerIndexPages(1).Count().ShouldBe(shape.PageCount);
        return shape;
    }

    internal static IndexKey Key(int value)
    {
        var bytes = new byte[960];
        // A long common prefix also fills the parent with wide separators.
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(^4), value);
        return new IndexKey(bytes);
    }

    internal static async Task<BTreeIndex> CreateAsync(IndexTestHarness harness, int count, bool unique = false)
    {
        var setup = await harness.BeginAsync();
        var index = await harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("tree", IndexKind.BTree, unique));
        await harness.CommitAsync(setup);
        await InsertAsync(harness, index, 0, count);
        return index;
    }

    private static async Task InsertAsync(IndexTestHarness harness, BTreeIndex index, int start, int count)
    {
        var insert = await harness.BeginAsync();
        for (int i = start; i < start + count; i++)
        {
            await index.InsertAsync(insert, Key(i), (ulong)i + 1);
        }
        await harness.CommitAsync(insert);
    }

    internal static async Task DeleteAsync(IndexTestHarness harness, BTreeIndex index, IEnumerable<int> keys)
    {
        var delete = await harness.BeginAsync();
        foreach (int i in keys) { await index.DeleteAsync(delete, Key(i), (ulong)i + 1); }
        await harness.CommitAsync(delete);
    }
}
