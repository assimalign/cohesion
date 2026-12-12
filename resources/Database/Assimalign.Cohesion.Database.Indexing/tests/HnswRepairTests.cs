using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswRepairTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: pruning a dead head drops empty levels without leaving any dead edge")]
    public async Task Prune_DeadHeadAndAbortedInsert_ShouldRepairEveryLayerAndLowerTheEntry()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var lower = Enumerable.Range(0, 256).Select(i => (ulong)i)
            .Where(i => HnswGraph.AssignLevel(i, 16) < 2).Take(80).ToArray();
        ulong promoted = Enumerable.Range(256, 4096).Select(i => (ulong)i).First(i => HnswGraph.AssignLevel(i, 16) >= 2);
        using (var seed = harness.Storage.BeginTransaction())
        {
            foreach (ulong reference in lower.Append(promoted))
            { await graph.InsertAsync(seed, PostingTestModel.View(10), reference, HnswTestModel.Point(reference % 11)); }
            seed.Commit();
        }
        graph.Pages.ReadState(graph.Pages.ReadHead().Entry).Reference.ShouldBe(promoted);
        using (var transaction = harness.Storage.BeginTransaction())
        {
            // The logical abort lost its undo ledger, while the physical insert survived.
            await graph.InsertAsync(transaction, PostingTestModel.View(20), 8192, HnswTestModel.Point(1));
            transaction.Commit();
        }
        using (var scrub = harness.Storage.BeginTransaction())
        {
            (await harness.IndexManager.PurgeWritersAsync(scrub, new HashSet<TransactionSequence> { new(20) })).ShouldBe(1L);
            scrub.Commit();
        }
        var deleted = lower.Where(i => i % 3 == 0).Append(promoted).ToArray();
        using (var deletion = harness.Storage.BeginTransaction())
        {
            foreach (ulong victim in deleted) { await graph.DeleteAsync(deletion, PostingTestModel.View(30), victim); }
            deletion.Commit();
        }

        HnswTestModel.FinishPrune(graph, new(31));

        HnswTestModel.AssertRepaired(graph, lower.Except(deleted));
        graph.Pages.ReadHead().Top.ShouldBeLessThan(2);
        foreach (ulong reference in deleted.Append(8192UL)) { graph.Pages.ReadLatest(reference).ShouldBe(0L); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: delete-all and reinsertion reuse element and side space over ten cycles")]
    [InlineData(1)]
    [InlineData(2000)]
    public async Task Prune_RepeatedEmptyAndRefill_ShouldReuseTheOriginalFootprint(int dimension)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness, dimension);
        var coordinates = new float[dimension];
        var references = Enumerable.Range(0, 22).Select(i => (ulong)i).ToArray();
        int initialPages = 0;
        for (int cycle = 0; cycle <= 10; cycle++)
        {
            var inserting = PostingTestModel.View((ulong)(10 + 2 * cycle));
            using (var seed = harness.Storage.BeginTransaction())
            {
                foreach (ulong reference in references)
                {
                    coordinates[0] = reference;
                    await graph.InsertAsync(seed, inserting, reference, DatabaseVector.Create(coordinates));
                }
                seed.Commit();
            }
            HnswTestModel.AssertRepaired(graph, references);
            int pages = harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner);
            if (cycle == 0) { initialPages = pages; }
            pages.ShouldBeLessThanOrEqualTo(initialPages);
            if (cycle == 10) { break; }
            var deleting = PostingTestModel.View(inserting.Owner.Value + 1);
            using (var remove = harness.Storage.BeginTransaction())
            {
                foreach (ulong victim in references) { await graph.DeleteAsync(remove, deleting, victim); }
                remove.Commit();
            }
            HnswTestModel.FinishPrune(graph, new(deleting.Owner.Value + 1)).ShouldBe(references.Length);
            HnswTestModel.AssertRepaired(graph, []);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: rollback of a committed delete statement before pruning preserves its original element")]
    public async Task Prune_UndoneDelete_ShouldPreserveTheOriginalLinksAndAddress()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        await graph.InsertAsync(writer, 1, HnswTestModel.Point(1));
        await graph.InsertAsync(writer, 2, HnswTestModel.Point(2));
        await harness.CommitAsync(writer);
        long original = graph.Pages.ReadLatest(1);
        var deleting = await harness.BeginAsync();
        var receipt = await graph.DeleteAsync(deleting, 1);
        await harness.LogicalRollbackAsync(deleting, async undo => await graph.UndoAsync(undo, receipt));

        HnswTestModel.FinishPrune(graph, new(deleting.Sequence.Value + 1)).ShouldBe(0L);

        graph.Pages.ReadLatest(1).ShouldBe(original);
        HnswTestModel.AssertRepaired(graph, [1UL, 2UL]);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: concurrent transactions and a pinned search make progress through purge brackets")]
    public async Task Prune_ConcurrentWritersAndSearch_ShouldPreserveAllSurvivors()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        using var storage = new UndoIndexTestStorage();
        HnswIndex? pruning = null;
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records,
            (bound, ct) => new ValueTask<long>(pruning!.Prune(bound, ct).Removed));
        var trees = BTreeIndexManager.Create(new BTreeIndexManagerOptions
        {
            Storage = storage,
            TransactionSource = context => coordinator.TryGetStorageTransaction(context, out var bracket)
                ? bracket : throw new InvalidOperationException(),
            LockManager = coordinator.LockManager,
        });
        var manager = HnswIndexManager.Create(trees);
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var graph = await coordinator.ApplyStatementAsync<HnswIndex>(seed, async _ =>
        {
            var created = await manager.CreateIndexAsync(seed, HnswTestModel.Owner, HnswTestModel.Name, 1, VectorMetric.L2);
            for (ulong i = 0; i < 56; i++) { await created.InsertAsync(seed, i, HnswTestModel.Point(i)); }
            return created;
        });
        await coordinator.CommitAsync(seed);
        pruning = graph;
        var oldDelete = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.ApplyStatementAsync<int>(oldDelete, async _ =>
        {
            for (ulong i = 0; i < 24; i++) { await graph.DeleteAsync(oldDelete, i); }
            return 0;
        });
        await coordinator.CommitAsync(oldDelete);

        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        using var workersReady = new CountdownEvent(3);
        using var repairStarted = new ManualResetEventSlim();
        using var readDuringRepair = new ManualResetEventSlim();
        using var wroteDuringPass = new ManualResetEventSlim();
        var before = Enumerable.Range(24, 32).Select(i => (ulong)i).ToArray();
        graph.AfterPruneCommitForTest = phase =>
        {
            if (phase == "Repair" && !repairStarted.IsSet)
            {
                repairStarted.Set();
                readDuringRepair.Wait(token);
            }
        };
        var writers = Enumerable.Range(0, 3).Select(number => DedicatedTestTask.Run(async () =>
        {
            var tx = await coordinator.BeginAsync(IsolationLevel.Snapshot, token);
            workersReady.Signal();
            repairStarted.Wait(token);
            for (int j = 0; j < 4; j++)
            {
                ulong victim = (ulong)(24 + number * 4 + j);
                await coordinator.ApplyStatementAsync<int>(tx, async _ =>
                {
                    await graph.DeleteAsync(tx, victim);
                    await graph.InsertAsync(tx, 100 + victim, HnswTestModel.Point(victim));
                    return 0;
                }, cancellationToken: token);
                wroteDuringPass.Set();
            }
            await coordinator.CommitAsync(tx);
        }, token)).ToArray();
        var read = DedicatedTestTask.Run(() =>
        {
            repairStarted.Wait(token);
            do
            {
                graph.Search(reader.Snapshot, HnswTestModel.Point(0), 100, cancellationToken: token)
                    .ToArray().Select(item => item.EntryReference).ShouldBe(before);
                readDuringRepair.Set();
            } while (writers.Any(writer => !writer.IsCompleted));
        }, token);
        var purge = DedicatedTestTask.Run(() =>
        {
            workersReady.Wait(token);
            do
            {
                // One actor grants one physical unit per apply-gate entry. After repair's
                // last bracket commits, allow a writer to invalidate the proof before detach.
                coordinator.RunVersionPurgePass(token);
                if (repairStarted.IsSet) { wroteDuringPass.Wait(token); }
            }
            while (writers.Any(writer => !writer.IsCompleted) || !readDuringRepair.IsSet);
        }, token);
        await Task.WhenAll(writers.Append(read).Append(purge)).WaitAsync(token);
        graph.AfterPruneCommitForTest = null;
        await coordinator.CommitAsync(reader);
        HnswTestModel.FinishPrune(graph, coordinator.PruneBound, token);
        // A pass pinned before the reader left may finish first, with its earlier horizon.
        HnswTestModel.FinishPrune(graph, coordinator.PruneBound, token);
        HnswTestModel.AssertRepaired(graph, Enumerable.Range(36, 20).Concat(Enumerable.Range(124, 12)).Select(i => (ulong)i));
    }
}
