using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswTransactionTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: old snapshots retain the original version through update, delete and insert")]
    public async Task Search_UpdateAndInsert_ShouldReturnOnlyTheVersionVisibleToEachReader()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var seed = await harness.BeginAsync();
        var origin = HnswTestModel.Point(0);
        await index.InsertAsync(seed, 7, origin);
        await index.InsertAsync(seed, 20, HnswTestModel.Point(3));
        await harness.CommitAsync(seed);
        var old = await harness.Manager.BeginAsync();
        var update = await harness.BeginAsync();
        await index.DeleteAsync(update, 7);
        await index.InsertAsync(update, 7, HnswTestModel.Point(4));
        await index.DeleteAsync(update, 20);
        await index.InsertAsync(update, 10, HnswTestModel.Point(-1));
        var concurrent = await harness.Manager.BeginAsync();

        VectorMatch[] original = [new(7, 0), new(20, 3)];
        VectorMatch[] changed = [new(10, 1), new(7, 4)];
        index.Search(update.Snapshot, origin, 4).ToArray().ShouldBe(changed);
        index.Search(old.Snapshot, origin, 4).ToArray().ShouldBe(original);
        index.Search(concurrent.Snapshot, origin, 4).ToArray().ShouldBe(original);
        await harness.CommitAsync(update);
        index.Search(old.Snapshot, origin, 4).ToArray().ShouldBe(original);
        index.Search(concurrent.Snapshot, origin, 4).ToArray().ShouldBe(original);
        var after = await harness.Manager.BeginAsync();
        index.Search(after.Snapshot, origin, 4).ToArray().ShouldBe(changed);
        await harness.Manager.CommitAsync(after);
        await harness.Manager.CommitAsync(concurrent);
        await harness.Manager.CommitAsync(old);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: logical rollback of a delete and replacement restores the original distances")]
    public async Task RollbackAsync_CommittedPhysicalStatements_ShouldRestorePretransactionResults()
    {
        using var storage = new UndoIndexTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var manager = CreateManager(storage, coordinator);
        var create = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var index = await coordinator.ApplyStatementAsync<HnswIndex>(create, async _ =>
        {
            var graph = await manager.CreateIndexAsync(create, HnswTestModel.Owner, HnswTestModel.Name, 1, VectorMetric.L2);
            for (ulong entry = 0; entry < 20; entry++)
            { (await graph.InsertAsync(create, entry, HnswTestModel.Point(entry))).Record(coordinator.VersionStore); }
            return graph;
        });
        await coordinator.CommitAsync(create);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var query = HnswTestModel.Point(3);
        var before = index.Search(writer.Snapshot, query, 30).ToArray();
        await coordinator.ApplyStatementAsync<int>(writer, async _ =>
        {
            (await index.DeleteAsync(writer, 3)).Record(coordinator.VersionStore);
            return 0;
        });
        var marker = await coordinator.CreateSavepointAsync(writer, CancellationToken.None);
        await coordinator.ApplyStatementAsync<int>(writer, async _ =>
        {
            (await index.InsertAsync(writer, 3, HnswTestModel.Point(250))).Record(coordinator.VersionStore);
            (await index.InsertAsync(writer, 100, query)).Record(coordinator.VersionStore);
            return 0;
        });
        index.Search(writer.Snapshot, query, 1).Span[0].ShouldBe(new VectorMatch(100, 0));
        await coordinator.RollbackToSavepointAsync(writer, marker, CancellationToken.None);
        index.Search(writer.Snapshot, query, 30).ToArray().ShouldBe(before.Where(item => item.EntryReference != 3));
        await coordinator.RollbackAsync(writer);
        var after = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        index.Search(after.Snapshot, query, 30).ToArray().ShouldBe(before);
        await coordinator.CommitAsync(after);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: purge at the deletion sequence preserves an older reader until its pin ends")]
    public async Task PruneAsync_DeletionAtHorizon_ShouldKeepOlderSnapshotResults()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var seed = await harness.BeginAsync();
        var query = HnswTestModel.Point(5);
        await index.InsertAsync(seed, 8, query);
        await harness.CommitAsync(seed);
        var reader = await harness.Manager.BeginAsync();
        var deleting = await harness.BeginAsync();
        await index.DeleteAsync(deleting, 8);
        await harness.CommitAsync(deleting);

        (await harness.IndexManager.PruneAsync(reader.Sequence)).ShouldBe(0L);
        (await harness.IndexManager.PruneAsync(deleting.Sequence)).ShouldBe(0L);
        index.Search(reader.Snapshot, query, 1).ToArray().ShouldBe(new VectorMatch[] { new(8, 0) });
        await harness.Manager.CommitAsync(reader);
        (await harness.IndexManager.PruneAsync(new(deleting.Sequence.Value + 1))).ShouldBe(1L);
        index.Search(PostingTestModel.View(), query, 1).IsEmpty.ShouldBeTrue();
        HnswTestModel.Walk(index).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: an uncommitted delete blocks reference reuse after its physical bracket commits")]
    public async Task InsertAsync_CompetingDelete_ShouldRequireVisibleDeletion()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(11);
        using (var seed = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(seed, PostingTestModel.View(10), 8, query);
            seed.Commit();
        }
        using (var statement = harness.Storage.BeginTransaction())
        {
            await index.DeleteAsync(statement, PostingTestModel.View(20), 8);
            statement.Commit();
        }
        var competing = PostingTestModel.View(21, 22, 20);
        using var rival = harness.Storage.BeginTransaction();
        await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(rival, competing, 8, query));
        rival.Rollback();
        index.Search(competing, query, 3).ToArray().ShouldBe(new VectorMatch[] { new(8, 0) });
        index.Search(PostingTestModel.View(20), query, 3).IsEmpty.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a stale writer cannot replace or delete a version it never saw")]
    public async Task InsertAsync_StaleSnapshot_ShouldRefuseVersionConflict()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var stale = await harness.BeginAsync();
        var first = await harness.BeginAsync();
        var point = HnswTestModel.Point(5);
        await index.InsertAsync(first, 12, point);
        await harness.CommitAsync(first);
        await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(stale, 12, point));
        await Should.ThrowAsync<IndexException>(async () => await index.DeleteAsync(stale, 12));
        await harness.RollbackAsync(stale);
        index.Search(PostingTestModel.View(), point, 2).ToArray().ShouldBe(new VectorMatch[] { new(12, 0) });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: all committed vertices are reachable after concurrent writers and a pinned reader")]
    public async Task InsertAsync_OverlappingTransactions_ShouldLeaveEveryCommittedVertexReachable()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var storage = new UndoIndexTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var manager = CreateManager(storage, coordinator);
        var create = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var graph = await coordinator.ApplyStatementAsync<HnswIndex>(create, async _ =>
        {
            var index = await manager.CreateIndexAsync(create, HnswTestModel.Owner, HnswTestModel.Name, 1, VectorMetric.L2);
            await index.InsertAsync(create, 0, HnswTestModel.Point(0));
            return index;
        });
        await coordinator.CommitAsync(create);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        using var ready = new CountdownEvent(4);
        using var start = new ManualResetEventSlim();
        var writes = Enumerable.Range(0, 4).Select(worker => DedicatedTestTask.Run(async () =>
        {
            var transaction = await coordinator.BeginAsync(IsolationLevel.Snapshot, timeout.Token);
            ready.Signal();
            start.Wait(timeout.Token);
            for (int i = 0; i < 16; i++)
            {
                ulong reference = (ulong)(worker * 16 + i + 1);
                await coordinator.ApplyStatementAsync<int>(transaction, async _ =>
                {
                    (await graph.InsertAsync(transaction, reference, HnswTestModel.Point(reference), timeout.Token)).Record(coordinator.VersionStore);
                    return 0;
                }, cancellationToken: timeout.Token);
            }
            await coordinator.CommitAsync(transaction);
        }, timeout.Token)).ToArray();
        ready.Wait(timeout.Token);
        var readers = DedicatedTestTask.Run(() =>
        {
            var query = HnswTestModel.Point(17);
            start.Set();
            do
            {
                graph.Search(reader.Snapshot, query, 100, cancellationToken: timeout.Token).ToArray().ShouldBe(new VectorMatch[] { new(0, 17) });
            } while (!writes.All(task => task.IsCompleted));
        }, timeout.Token);
        await Task.WhenAll(writes.Append(readers)).WaitAsync(timeout.Token);
        await coordinator.CommitAsync(reader);
        HnswTestModel.Walk(graph).ShouldBe(Enumerable.Range(0, 65).Select(reference => (ulong)reference));
    }

    private static HnswIndexManager CreateManager(UndoIndexTestStorage storage, TransactionCoordinator coordinator)
        => HnswIndexManager.Create(BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = storage,
            TransactionSource = context => coordinator.TryGetStorageTransaction(context, out var bracket)
                ? bracket : throw new InvalidOperationException(),
            LockManager = coordinator.LockManager,
        }));
}
