using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingUndoTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting undo: coordinator savepoint retains a pre-marker deletion and full rollback restores the original document")]
    public async Task RollbackToSavepointAsync_DuplicateReceiptAcrossMarker_ShouldPreserveEarlierDeletionUntilLogicalAbort()
    {
        using var storage = new UndoIndexTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var directory = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = storage,
            TransactionSource = context => coordinator.TryGetStorageTransaction(context, out var physical)
                ? physical : throw new InvalidOperationException(),
            LockManager = coordinator.LockManager,
        });
        var postings = PostingIndexManager.Create(directory);
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var initial = PostingTestModel.Term(1, [3, 1]);
        var replacement = PostingTestModel.Term(1, [9, 2]);
        var index = await coordinator.ApplyStatementAsync<PostingIndex>(seed, async _ =>
        {
            var created = await postings.CreateIndexAsync(seed, 147, "ledger");
            (await created.InsertAsync(seed, 8, 12, [initial])).Record(coordinator.VersionStore);
            return created;
        });
        await coordinator.CommitAsync(seed);
        var pinned = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var deletion = await coordinator.ApplyStatementAsync<PostingUndo>(writer, async _ =>
        {
            var undo = await index.DeleteAsync(writer, 8, [initial]);
            undo.Record(coordinator.VersionStore);
            return undo;
        });
        var marker = await coordinator.CreateSavepointAsync(writer, CancellationToken.None);
        await coordinator.ApplyStatementAsync<int>(writer, async _ =>
        {
            deletion.Record(coordinator.VersionStore);
            var insertion = await index.InsertAsync(writer, 8, 31, [replacement]);
            insertion.Record(coordinator.VersionStore);
            return 0;
        });
        index.GetDocumentLength(writer.Snapshot, 8).ShouldBe(31);
        index.GetCounters(initial.Term).TotalDocumentLength.ShouldBe(43L);

        // Remove the post-marker insert. Re-recording the same delete after the
        // marker must not release the tombstone that the first statement owns.
        await coordinator.RollbackToSavepointAsync(writer, marker, CancellationToken.None);
        index.GetDocumentLength(writer.Snapshot, 8).ShouldBeNull();
        (await PostingTestModel.ReferencesAsync(index, writer.Snapshot, initial.Term)).ShouldBeEmpty();
        index.GetDocumentLength(pinned.Snapshot, 8).ShouldBe(12);
        index.GetCounters(initial.Term).ShouldBe(new PostingCounters(1, 1, 12));

        // End the logical writer after both of its physical statements committed.
        await coordinator.RollbackAsync(writer);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await using var cursor = index.OpenCursor(reader.Snapshot, initial.Term);
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.CurrentEntryReference.ShouldBe(8UL);
        cursor.CurrentPayload.ToArray().ShouldBe(initial.Payload.ToArray());
        (await cursor.MoveNextAsync()).ShouldBeFalse();
        index.GetDocumentLength(reader.Snapshot, 8).ShouldBe(12);
        index.GetCounters(initial.Term).ShouldBe(new PostingCounters(1, 1, 12));
        await coordinator.CommitAsync(reader);
        await coordinator.CommitAsync(pinned);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting undo: repeated ledger entries preserve the earlier version and its counts")]
    public async Task UndoAsync_RepeatedInsertAndDeleteReceipts_ShouldRestoreExactPriorVersion()
    {
        // Arrange: an update retains a term and changes its positional bytes and length.
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var a = PostingTestModel.Term(1, [2, 4]);
        var b = PostingTestModel.Term(3, [5]);
        var replacement = PostingTestModel.Term(1, [7]);
        var seed = await harness.BeginAsync();
        await index.InsertAsync(seed, 7, 11, [a, b]);
        await harness.CommitAsync(seed);
        var reader = await harness.Manager.BeginAsync();
        var writer = await harness.BeginAsync();
        var deletion = await index.DeleteAsync(writer, 7, [a, b]);
        var insertion = await index.InsertAsync(writer, 7, 23, [replacement]);

        // Act: the reader sees exactly one old version, and the writer sees exactly one new version.
        await CheckAsync(reader.Snapshot, [2, 4], 11);
        await CheckAsync(writer.Snapshot, [7], 23);
        index.GetCounters(a.Term).PostingCount.ShouldBe(2);
        await harness.LogicalRollbackAsync(writer, async bracket =>
        {
            await index.UndoAsync(bracket, insertion);
            await index.UndoAsync(bracket, insertion);
            await index.UndoAsync(bracket, deletion);
            await index.UndoAsync(bracket, deletion);
        });

        // Assert: stale receipts from a different writer cannot clear its tombstone or erase its insert.
        var later = await harness.BeginAsync();
        await index.DeleteAsync(later, 7, [a, b]);
        await index.InsertAsync(later, 7, 37, [replacement]);
        await harness.CommitAsync(later);
        using (var replay = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(replay, deletion);
            await index.UndoAsync(replay, insertion);
            replay.Commit();
        }
        await CheckAsync(reader.Snapshot, [2, 4], 11);
        await CheckAsync(PostingTestModel.View(), [7], 37);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), b.Term)).ShouldBeEmpty();
        var counters = index.GetCounters(a.Term);
        counters.EntryCount.ShouldBe(2);
        counters.TotalDocumentLength.ShouldBe(48);
        counters.PostingCount.ShouldBe(2);
        await harness.Manager.CommitAsync(reader);

        async Task CheckAsync(TransactionSnapshot snapshot, byte[] payload, int length)
        {
            await using var cursor = index.OpenCursor(snapshot, a.Term);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(7UL);
            cursor.CurrentPayload.ToArray().ShouldBe(payload);
            (await cursor.MoveNextAsync()).ShouldBeFalse();
            index.GetDocumentLength(snapshot, 7).ShouldBe(length);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: competing writers cannot create two live copies of a document")]
    public async Task InsertAsync_CompetingWriterWithStaleSnapshot_ShouldRetainOneLiveVersion()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(1, [1]);
        var first = await harness.BeginAsync();
        var stale = await harness.BeginAsync();
        await index.InsertAsync(first, 5, 3, [term]);
        (await PostingTestModel.ReferencesAsync(index, stale.Snapshot, term.Term)).ShouldBeEmpty();
        await harness.CommitAsync(first);

        await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(stale, 5, 20, [term]));
        await harness.RollbackAsync(stale);
        (await PostingTestModel.ReferencesAsync(index, PostingTestModel.View(), term.Term)).ShouldBe(new ulong[] { 5 });
        index.GetCounters(term.Term).TotalDocumentLength.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a competing bracket cannot reuse a reference behind an uncommitted deletion")]
    public async Task InsertAsync_UncommittedDelete_ShouldRefuseWhileAllOtherReferencesRemainReadable()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(2, [12]);
        var accepted = PostingTestModel.View(10);
        using (var setup = harness.Storage.BeginTransaction())
        {
            foreach (ulong reference in new ulong[] { 0, 1, 3 })
            {
                await index.InsertAsync(setup, accepted, reference, 5, [term]);
            }
            setup.Commit();
        }
        // One logical writer has completed its statement, but its logical transaction stays open.
        var deleting = PostingTestModel.View(20);
        using (var statement = harness.Storage.BeginTransaction())
        {
            await index.DeleteAsync(statement, deleting, 1, [term]);
            statement.Commit();
        }
        var rival = PostingTestModel.View(21, 22, 20);
        var before = PostingTestModel.View(0, 20);
        var outside = PostingTestModel.View(0, 22, 20, 21);
        using var failed = harness.Storage.BeginTransaction();

        await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(failed, rival, 1, 7, [term]));

        foreach (var reader in new[] { before, rival, outside })
        {
            (await PostingTestModel.ReferencesAsync(index, reader, term.Term)).ShouldBe(new ulong[] { 0, 1, 3 });
        }
        (await PostingTestModel.ReferencesAsync(index, deleting, term.Term)).ShouldBe(new ulong[] { 0, 3 });
        failed.Rollback();
        index.GetCounters(term.Term).PostingCount.ShouldBe(3L);
        index.GetCounters(term.Term).TotalDocumentLength.ShouldBe(15L);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: duplicate same-writer insert and a receipt for a different physical structure are refused")]
    public async Task UndoAsync_ReceiptForAnotherIndex_ShouldRefuseAndKeepBothStructuresIntact()
    {
        await using var harness = new IndexTestHarness();
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var create = await harness.BeginAsync();
        var other = await manager.CreateIndexAsync(create, 345, "other");
        await harness.CommitAsync(create);
        var term = PostingTestModel.Term(1, [9]);
        var writer = PostingTestModel.View(30);
        PostingUndo receipt;
        using (var insert = harness.Storage.BeginTransaction())
        {
            receipt = await index.InsertAsync(insert, writer, 1, 3, [term]);
            await other.InsertAsync(insert, writer, 1, 5, [term]);
            insert.Commit();
        }
        using (var duplicate = harness.Storage.BeginTransaction())
        {
            await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(duplicate, writer, 1, 8, [term]));
            duplicate.Rollback();
        }
        using (var undo = harness.Storage.BeginTransaction())
        {
            await Should.ThrowAsync<IndexException>(async () => await other.UndoAsync(undo, receipt));
            undo.Rollback();
        }
        index.GetCounters(term.Term).TotalDocumentLength.ShouldBe(3L);
        other.GetCounters(term.Term).TotalDocumentLength.ShouldBe(5L);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Posting undo: a savepoint rollback can retry, and its stale receipt cannot undo a later statement of the same writer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoAsync_ReissuedStatementInSameTransaction_ShouldIgnoreStaleReceipt(bool delete)
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(1, [8]);
        var own = PostingTestModel.View(30);
        if (delete)
        {
            using var seed = harness.Storage.BeginTransaction();
            await index.InsertAsync(seed, PostingTestModel.View(10), 5, 3, [term]);
            seed.Commit();
        }
        // Commit only the statement's physical work. The logical writer remains active
        // through the aborted undo attempt, its retry, and a new statement after the savepoint.
        var previous = await StatementAsync(3);
        using (var interrupted = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(interrupted, previous);
            interrupted.Rollback();
        }
        index.GetDocumentLength(own, 5).ShouldBe(delete ? null : (int?)3);
        using (var retry = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(retry, previous);
            retry.Commit();
        }
        index.GetDocumentLength(own, 5).ShouldBe(delete ? (int?)3 : null);

        var current = await StatementAsync(9);
        using (var stale = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(stale, previous);
            stale.Commit();
        }
        index.GetDocumentLength(own, 5).ShouldBe(delete ? null : (int?)9);
        var expected = delete ? Array.Empty<ulong>() : new ulong[] { 5 };
        (await PostingTestModel.ReferencesAsync(index, own, term.Term)).ShouldBe(expected);
        index.GetCounters(term.Term).PostingCount.ShouldBe(1L);
        index.GetCounters(term.Term).EntryCount.ShouldBe(1L);
        using (var final = harness.Storage.BeginTransaction())
        {
            await index.UndoAsync(final, current);
            final.Commit();
        }
        index.GetDocumentLength(own, 5).ShouldBe(delete ? (int?)3 : null);

        async Task<PostingUndo> StatementAsync(int length)
        {
            using var statement = harness.Storage.BeginTransaction();
            var receipt = delete ? await index.DeleteAsync(statement, own, 5, [term])
                : await index.InsertAsync(statement, own, 5, length, [term]);
            statement.Commit();
            return receipt;
        }
    }
}
