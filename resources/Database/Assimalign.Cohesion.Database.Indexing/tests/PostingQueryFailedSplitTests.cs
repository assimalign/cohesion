using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingQueryFailedSplitTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting query waits for rollback of a narrowed leaf across attached handles")]
    public async Task MoveNextAsync_FailedNonrootSplit_ShouldResumeCommittedReferenceAfterRollback()
    {
        // Arrange: reference 22 is in the full rightmost leaf. A split will move it to a new
        // sibling before publishing the sibling's edge in the parent.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = new PostingTerm(PostingTerm.EncodeKey("needle"), new byte[PostingIndex.MaxPayloadLength]);
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (ulong i = 0; i < 23; i++)
            { await index.InsertAsync(seed, PostingTestModel.View(10), i, 3, [term], CancellationToken.None); }
            seed.Commit();
        }
        var parent = harness.Storage.GetOwnerIndexPages(PostingTestModel.Owner).Single(page =>
        {
            using var pin = harness.Storage.PageManager.GetPage(page);
            var body = pin.Page.AsBodySpan();
            return body.StartsWith("PGST"u8) && body[5] == 1;
        });
        long right;
        using (var pin = harness.Storage.PageManager.GetPage(parent))
        { right = BinaryPrimitives.ReadInt64LittleEndian(pin.Page.AsBodySpan()[72..]); }

        var query = TextQuery.ParseLiteral("needle");
        var snapshot = PostingTestModel.View(20, 30);
        var directory = PostingIndexManager.Create(BTreeIndexManager.Create(harness.IndexManager.Options), [index.Registration]);
        directory.TryGetIndex(PostingTestModel.Owner, PostingTestModel.Name, out var reader).ShouldBeTrue();
        await using var resumed = reader.OpenScan(snapshot, query, startReference: 22);
        await using var canceled = reader.OpenScan(snapshot, query, startReference: 22);

        // Act: fail at the first posting page visit after the old leaf was narrowed. The
        // hook only reads the pinned raw page, without reentering any index operation.
        using var failed = harness.Storage.BeginTransaction();
        index.PageVisitedForTest = () =>
        {
            using var pin = harness.Storage.PageManager.GetPage((PageId)right);
            if (BinaryPrimitives.ReadUInt16LittleEndian(pin.Page.AsBodySpan()[6..]) < 15)
            { throw new IOException("Interrupted split publication."); }
        };
        try
        {
            await Should.ThrowAsync<IOException>(async () =>
                await index.InsertAsync(failed, PostingTestModel.View(30), 23, 3, [term], CancellationToken.None));
        }
        finally { index.PageVisitedForTest = null; }

        // A rival that never obtained the metadata page cannot release the failed writer's guard.
        using (var rival = harness.Storage.BeginTransaction())
        {
            await Should.ThrowAsync<StorageTransactionException>(async () =>
                await reader.InsertAsync(rival, PostingTestModel.View(31), 25, 3, [term], CancellationToken.None));
            rival.Rollback();
        }
        await using (var limited = reader.OpenScan(snapshot, query, visitLimit: 3, startReference: 22))
        {
            (await limited.MoveNextAsync(CancellationToken.None)).ShouldBeFalse();
            limited.StoppedAtBound.ShouldBeTrue();
        }

        // Assert: while the parent still routes reference 22 to the wrong leaf, cancellation
        // and visit bounds work. A reader with budget remaining survives rollback at this snapshot.
        var limit = TimeSpan.FromSeconds(10);
        using var stop = new CancellationTokenSource(limit);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.QueryReadTimedForTest = _ => attempted.TrySetResult();
        try
        {
            var cancelMove = DedicatedTestTask.Run(async () => await canceled.MoveNextAsync(stop.Token));
            await attempted.Task.WaitAsync(limit);
            stop.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(async () => await cancelMove.WaitAsync(limit));

            attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var surviving = DedicatedTestTask.Run(async () => await resumed.MoveNextAsync(CancellationToken.None));
            await attempted.Task.WaitAsync(limit);
            failed.Rollback();
            (await surviving.WaitAsync(limit)).ShouldBeTrue();
            resumed.CurrentEntryReference.ShouldBe(22UL);
            (await resumed.MoveNextAsync(CancellationToken.None)).ShouldBeFalse();
            resumed.StoppedAtBound.ShouldBeFalse();
        }
        finally { reader.QueryReadTimedForTest = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting query fails with the storage's error when the rollback it waits for cannot restore the index")]
    public async Task MoveNextAsync_RollbackCannotRestore_ShouldThrowTheStorageError()
    {
        // Arrange: a failed insert, whose changed pages then leave the pool for pages that stay pinned.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = new PostingTerm(PostingTerm.EncodeKey("needle"), new byte[PostingIndex.MaxPayloadLength]);
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (ulong i = 0; i < 23; i++)
            { await index.InsertAsync(seed, PostingTestModel.View(10), i, 3, [term], CancellationToken.None); }
            seed.Commit();
        }
        await using var scan = index.OpenScan(PostingTestModel.View(20, 30), TextQuery.ParseLiteral("needle"));
        using var failed = harness.Storage.BeginTransaction();
        int visits = 0;
        index.PageVisitedForTest = () => { if (++visits == 8) { throw new IOException("Interrupted insert."); } };
        try
        {
            await Should.ThrowAsync<IOException>(async () =>
                await index.InsertAsync(failed, PostingTestModel.View(30), 23, 3, [term], CancellationToken.None));
        }
        finally { index.PageVisitedForTest = null; }
        var pins = PinEveryFrame(harness);
        var limit = TimeSpan.FromSeconds(10);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        index.QueryReadTimedForTest = _ => attempted.TrySetResult();
        try
        {
            var waiting = DedicatedTestTask.Run(async () => await scan.MoveNextAsync(CancellationToken.None));
            await attempted.Task.WaitAsync(limit);

            // Act
            var error = Should.Throw<StorageOfflineException>(failed.Rollback);

            // Assert
            error.Cause.ShouldBe(StorageOfflineCause.PageRestore);
            var refusal = await Should.ThrowAsync<StorageOfflineException>(async () => await waiting.WaitAsync(limit));
            refusal.Cause.ShouldBe(StorageOfflineCause.PageRestore);
        }
        finally
        {
            index.QueryReadTimedForTest = null;
            foreach (var pin in pins) { pin.Dispose(); }
        }
    }

    private static List<StoragePageHandle> PinEveryFrame(IndexTestHarness harness)
    {
        var pins = new List<StoragePageHandle>();
        using var bracket = harness.Storage.BeginTransaction();
        for (int i = 0; i < harness.Storage.BufferPoolCapacity; i++)
        { pins.Add(harness.Storage.AllocatePageForWrite(bracket, PageType.Data, ownerId: 99)); }
        bracket.Commit();
        return pins;
    }
}
