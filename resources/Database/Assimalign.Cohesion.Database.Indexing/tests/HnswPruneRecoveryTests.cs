using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswPruneRecoveryTests
{
    private readonly ITestOutputHelper _output;

    public HnswPruneRecoveryTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: failed neighbor repair restores every page before search and a scan step can enter")]
    public async Task Prune_FailedLiveNeighborRepair_ShouldRestorePagesBeforeBothReadersResume()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        var snapshot = PostingTestModel.View();
        float[] coordinates = [0, 99, 0.5f, 20, 1];
        var addresses = new long[coordinates.Length];
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (int i = 0; i < coordinates.Length; i++)
            {
                var insert = await graph.InsertAsync(seed, PostingTestModel.View(10), (ulong)i, HnswTestModel.Point(coordinates[i]));
                addresses[i] = insert.Element;
            }
            graph.Latch.EnterWrite();
            try
            {
                // At breadth two, opening at zero expands zero and four. The
                // old four -> one edge hides the nearer two until a later step.
                graph.Pages.SetNeighbors(seed, addresses[0], 0, [addresses[4]]);
                graph.Pages.SetNeighbors(seed, addresses[4], 0, [addresses[1]]);
            }
            finally { graph.Latch.ExitWrite(); }
            seed.Commit();
        }
        using (var deletion = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(deletion, PostingTestModel.View(20), 1);
            deletion.Commit();
        }
        graph.Prune(new(21), default);
        graph.Pages.ReadPrunePosition().Phase.ShouldBe(HnswPages.PrunePhase.Repair);
        graph.Pages.ReadTail().ShouldBe(addresses[4]);
        var original = harness.Storage.GetOwnerIndexPages(HnswTestModel.Owner).ToDictionary(id => id, id =>
        {
            using var page = harness.Storage.PageManager.GetPage(id);
            return page.Page.AsBodySpan().ToArray();
        });
        graph.Search(snapshot, query, 2, 2).ToArray().Select(row => row.EntryReference).ShouldBe(new ulong[] { 0, 4 });
        await using var scan = graph.OpenScan(snapshot, query, efSearch: 1);
        (await scan.ReadBatchAsync(1)).ToArray().ShouldBe(new VectorMatch[] { new(0, 0) });
        scan.Steps.ShouldBe(1);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cleanup = new ManualResetEventSlim();
        using var requesting = new CountdownEvent(2);
        using var returned = new CountdownEvent(2);
        var threads = new Thread[2];
        var search = DedicatedTestTask.Run(() =>
        {
            StartReader(0);
            try { return graph.Search(snapshot, query, 2, 2, timeout.Token).ToArray()[1].EntryReference; }
            finally { returned.Signal(); }
        });
        var resume = DedicatedTestTask.Run(async () =>
        {
            StartReader(1);
            try { return (await scan.ReadBatchAsync(1, timeout.Token)).ToArray()[0].EntryReference; }
            finally { returned.Signal(); }
        });
        var injected = new IOException("Injected failure after repairing the live tail.");
        graph.AfterPruneElementForTest = () =>
        {
            var links = new long[2 * graph.Pages.M];
            int count = graph.Pages.ReadNeighbors(addresses[4], 0, links, includeChain: false);
            links[..count].ShouldContain(addresses[2]);
            links[..count].ShouldNotContain(addresses[1]);
            throw injected;
        };
        int returnedBeforeRollback = -1;
        graph.BeforePruneRollbackForTest = () =>
        {
            // Probe on the grant thread: a shared acquisition on its own writer
            // fails immediately. With a gap, hold rollback until BOTH real reads
            // record the partially repaired topology, independent of scheduling.
            bool exposed;
            try { graph.Latch.EnterRead(); graph.Latch.ExitRead(); exposed = true; }
            catch (LockRecursionException) { exposed = false; }
            cleanup.Set();
            requesting.Wait(timeout.Token);
            if (exposed) { returned.Wait(timeout.Token); }
            else
            {
                SpinWait.SpinUntil(() => threads.All(thread => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0),
                    TimeSpan.FromSeconds(10)).ShouldBeTrue();
            }
            returnedBeforeRollback = 2 - returned.CurrentCount;
        };
        try
        {
            var error = await DedicatedTestTask.Run(() => Should.Throw<IOException>(() => graph.Prune(new(21), default)));
            error.ShouldBeSameAs(injected);
        }
        finally
        {
            graph.AfterPruneElementForTest = null;
            graph.BeforePruneRollbackForTest = null;
            cleanup.Set();
        }
        var observed = await Task.WhenAll(search, resume).WaitAsync(timeout.Token);
        scan.Steps.ShouldBe(2);
        harness.Storage.GetOwnerIndexPages(HnswTestModel.Owner).OrderBy(id => (long)id).ShouldBe(original.Keys.OrderBy(id => (long)id));
        foreach (var (id, bytes) in original)
        {
            using var page = harness.Storage.PageManager.GetPage(id);
            page.Page.AsBodySpan().SequenceEqual(bytes).ShouldBeTrue($"restored owner page {id}");
        }
        HnswTestModel.Walk(graph).ShouldBe(new ulong[] { 0, 1, 2, 3, 4 });
        HnswTestModel.FinishPrune(graph, new(21)).ShouldBe(1L);
        HnswTestModel.AssertRepaired(graph, [0UL, 2UL, 3UL, 4UL]);
        observed.ShouldBe(new ulong[] { 4, 4 });
        returnedBeforeRollback.ShouldBe(0);

        void StartReader(int index)
        {
            cleanup.Wait(timeout.Token);
            threads[index] = Thread.CurrentThread;
            requesting.Signal();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: torn repair, entry and reclaim brackets reopen and resume without dangling edges")]
    public async Task PruneAsync_PowerLossAtEachWrite_ShouldRecoverAndResume()
    {
        ulong promoted = Enumerable.Range(4, 1024).Select(i => (ulong)i).First(i => HnswGraph.AssignLevel(i, 16) > 0);
        ulong[] survivors = [1, 3];
        int writes = await CutAsync(0);
        writes.ShouldBeGreaterThan(0);
        for (int cut = 1; cut <= writes; cut++) { await CutAsync(cut); }
        _output.WriteLine($"Reopened {writes} torn writes across repair, entry replacement and slot reclamation.");

        async Task<int> CutAsync(int cut)
        {
            var point = new CrashPoint { DurableSectors = 1 };
            var data = new CrashSimulationStream(true, point, "data");
            var journal = new CrashSimulationStream(false, point, "journal");
            var harness = new IndexTestHarness(data, journal);
            var (manager, graph) = await HnswTestModel.CreateAsync(harness, 2000);
            var registrations = manager.ExportRegistrations();
            using (var seed = harness.Storage.BeginTransaction())
            {
                foreach (ulong reference in new ulong[] { promoted, 0, 1, 2, 3 })
                { await graph.InsertAsync(seed, PostingTestModel.View(10), reference, Point(reference)); }
                seed.Commit();
            }
            graph.Pages.ReadState(graph.Pages.ReadHead().Entry).Reference.ShouldBe(promoted);
            using (var deletes = harness.Storage.BeginTransaction())
            {
                foreach (ulong reference in new ulong[] { promoted, 0, 2 })
                { await graph.DeleteAsync(deletes, PostingTestModel.View(20), reference); }
                deletes.Commit();
            }
            harness.Storage.Checkpoint();
            harness.Storage.BufferPoolCapacity = 4;
            var phases = new List<string>();
            graph.AfterPruneCommitForTest = phase =>
            {
                phases.Add(phase);
                harness.Storage.PageManager.FlushAll();
            };

            int start = point.Writes;
            if (cut != 0) { point.CrashAtWrite = start + cut; }
            try
            {
                (await harness.IndexManager.PruneAsync(new(21))).ShouldBe(3);
                phases.ShouldBe(new[] { "Discover", "Repair", "Detach", "Entry", "Reclaim" });
            }
            catch (Exception) when (point.HasCrashed) { }
            int count = point.Writes - start;
            var dataImage = data.CaptureDurable();
            var journalImage = journal.CaptureDurable();
            try { await harness.DisposeAsync(); }
            catch (Exception) when (point.HasCrashed) { }
            point.HasCrashed.ShouldBe(cut != 0);

            await using var reopened = IndexTestHarness.Reopen(dataImage, journalImage, []);
            var recovered = HnswIndexManager.Create(reopened.IndexManager, registrations);
            recovered.TryGetIndex(HnswTestModel.Owner, HnswTestModel.Name, out var index).ShouldBeTrue();
            // This physical oracle opens every outgoing edge, including invisible
            // routing elements in brackets that precede entry replacement.
            var reachable = HnswTestModel.Walk(index);
            foreach (ulong survivor in survivors) { reachable.ShouldContain(survivor); }
            index.Search(PostingTestModel.View(), Point(0), 10).ToArray().Select(row => row.EntryReference).ShouldBe(survivors);
            await reopened.IndexManager.PruneAsync(new(21));
            HnswTestModel.Walk(index).ShouldBe(survivors);
            using var insert = reopened.Storage.BeginTransaction();
            await index.InsertAsync(insert, PostingTestModel.View(30), promoted, Point(promoted));
            insert.Commit();
            HnswTestModel.Walk(index).ShouldBe(survivors.Append(promoted).Order());
            return count;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a writer between detachment and entry publication cannot link to retired slots")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertAsync_AfterDeadHeadDetached_ShouldPreserveReachabilityWhenPruningResumes(bool commit)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var point = HnswTestModel.Point(1);
        ulong promoted = Enumerable.Range(4, 1024).Select(i => (ulong)i).First(i => HnswGraph.AssignLevel(i, 16) > 0);
        using (var seed = harness.Storage.BeginTransaction())
        {
            foreach (ulong id in new ulong[] { promoted, 1, 2, 3 })
            { await graph.InsertAsync(seed, PostingTestModel.View(10), id, point); }
            seed.Commit();
        }
        using (var deletes = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(deletes, PostingTestModel.View(20), promoted);
            await graph.DeleteAsync(deletes, PostingTestModel.View(20), 2);
            deletes.Commit();
        }
        for (int grant = 0; grant < 3; grant++) { graph.Prune(new(21), default); }
        graph.Pages.ReadPrunePosition().Phase.ShouldBe(HnswPages.PrunePhase.Entry);
        using (var insert = harness.Storage.BeginTransaction())
        {
            await graph.InsertAsync(insert, PostingTestModel.View(30), 100, point);
            if (commit) { insert.Commit(); }
            else { insert.Rollback(); }
        }
        (await harness.IndexManager.PruneAsync(new(21))).ShouldBe(2);
        ulong[] expected = commit ? [1, 3, 100] : [1, 3];
        HnswTestModel.Walk(graph).ShouldBe(expected);
        graph.Search(PostingTestModel.View(), point, 10).ToArray().Select(row => row.EntryReference).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: cancellation after the first freed slot rolls back the grant and its continuation")]
    public async Task PruneAsync_CancelDuringReclaim_ShouldRestoreRetiredSlotAndResumeOnce()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var vector = HnswTestModel.Point(0);
        using (var seed = harness.Storage.BeginTransaction())
        {
            foreach (ulong id in new ulong[] { 6, 1, 2, 3 })
            { await graph.InsertAsync(seed, PostingTestModel.View(10), id, vector); }
            seed.Commit();
        }
        long head = graph.Pages.ReadHead().Entry;
        using (var deletes = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(deletes, PostingTestModel.View(20), 6);
            await graph.DeleteAsync(deletes, PostingTestModel.View(20), 2);
            deletes.Commit();
        }
        for (int grant = 0; grant < 3; grant++) { graph.Prune(new(21), default); }
        graph.Pages.ReadState(head).Older.ShouldNotBe(0);
        graph.Prune(new(21), default);
        var position = graph.Pages.ReadPrunePosition();
        position.Phase.ShouldBe(HnswPages.PrunePhase.Reclaim);
        graph.Pages.ReadState(head).Older.ShouldBe(0);
        using var cancellation = new CancellationTokenSource();
        int reclaimedInBracket = 0;
        graph.AfterPruneElementForTest = () =>
        {
            reclaimedInBracket++;
            cancellation.Cancel();
        };

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await harness.IndexManager.PruneAsync(new(21), cancellation.Token));

        reclaimedInBracket.ShouldBe(1);
        graph.AfterPruneElementForTest = null;
        graph.Pages.ReadPrunePosition().Retired.ShouldBe(position.Retired);
        graph.Pages.ReadState(position.Retired).Tombstone.ShouldBeTrue();
        HnswTestModel.Walk(graph).ShouldBe(new ulong[] { 1, 3 });
        (await harness.IndexManager.PruneAsync(new(21))).ShouldBe(2);
        (await harness.IndexManager.PruneAsync(new(21))).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: clean purge grants leave the journal alone and later horizons collect deferred deletes")]
    public async Task PruneAsync_CleanAndHorizonProtectedGraphs_ShouldWriteOnlyForPendingWork()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var vector = HnswTestModel.Point(1);
        using (var seed = harness.Storage.BeginTransaction())
        {
            for (ulong id = 0; id < 37; id++) { await graph.InsertAsync(seed, PostingTestModel.View(10), id, vector); }
            seed.Commit();
        }
        long cleanLength = harness.Storage.Journal.Length;
        (await harness.IndexManager.PruneAsync(new(20))).ShouldBe(0);
        harness.Storage.Journal.Length.ShouldBe(cleanLength);

        using (var deletes = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(deletes, PostingTestModel.View(20), 0);
            await graph.DeleteAsync(deletes, PostingTestModel.View(21), 1);
            deletes.Commit();
        }
        (await harness.IndexManager.PruneAsync(new(20))).ShouldBe(0);
        (await harness.IndexManager.PruneAsync(new(21))).ShouldBe(1);
        // The completed pass saw both an eligible deletion and a protected one.
        (await harness.IndexManager.PruneAsync(new(22))).ShouldBe(1);
        cleanLength = harness.Storage.Journal.Length;
        (await harness.IndexManager.PruneAsync(new(23))).ShouldBe(0);
        harness.Storage.Journal.Length.ShouldBe(cleanLength);
        HnswTestModel.Walk(graph).ShouldBe(Enumerable.Range(2, 35).Select(id => (ulong)id));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a savepoint tombstone above the horizon cannot displace a surviving entry point")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PruneAsync_ProtectedUndoHead_ShouldSelectTheHighestVisibleCandidate(bool alsoDeleteHead)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var vector = HnswTestModel.Point(0);
        const ulong survivor = 29; // Level one. Reference six has level three.
        using (var seed = harness.Storage.BeginTransaction())
        {
            await graph.InsertAsync(seed, PostingTestModel.View(10), survivor, vector);
            if (alsoDeleteHead) { await graph.InsertAsync(seed, PostingTestModel.View(10), 6, vector); }
            seed.Commit();
        }
        ulong protectedReference = alsoDeleteHead
            ? Enumerable.Range(7, 4096).Select(i => (ulong)i).First(i => HnswGraph.AssignLevel(i, 16) == 2)
            : 6;
        HnswUndo receipt;
        using (var insert = harness.Storage.BeginTransaction())
        {
            receipt = await graph.InsertAsync(insert, PostingTestModel.View(60), protectedReference, vector);
            insert.Commit();
        }
        using (var undo = harness.Storage.BeginTransaction())
        {
            await graph.UndoAsync(undo, receipt);
            undo.Commit();
        }
        if (alsoDeleteHead)
        {
            using var delete = harness.Storage.BeginTransaction();
            await graph.DeleteAsync(delete, PostingTestModel.View(20), 6);
            delete.Commit();
        }

        (await harness.IndexManager.PruneAsync(new(50))).ShouldBe(alsoDeleteHead ? 1L : 0L);

        long live = graph.Pages.ReadLatest(survivor);
        graph.Pages.ReadHead().ShouldBe((live, 1));
        graph.Search(PostingTestModel.View(), vector, 10).ToArray().ShouldBe(new VectorMatch[] { new(survivor, 0d) });
        var edges = new long[2 * graph.Pages.M];
        foreach (long id in new[] { live, receipt.Element })
        {
            for (int layer = 0; layer <= graph.Pages.ReadLevel(id); layer++)
            { graph.Pages.ReadNeighbors(id, layer, edges, includeChain: false).ShouldBe(0); }
        }

        using (var delete = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(delete, PostingTestModel.View(51), survivor);
            delete.Commit();
        }
        (await harness.IndexManager.PruneAsync(new(52))).ShouldBe(1L);
        graph.Pages.ReadHead().Entry.ShouldBe(receipt.Element);
        graph.Search(PostingTestModel.View(), vector, 10).IsEmpty.ShouldBeTrue();
        (await harness.IndexManager.PruneAsync(new(61))).ShouldBe(1L);
        graph.Pages.ReadHead().ShouldBe((0L, 0));
    }

    private static DatabaseVector Point(ulong reference)
    {
        var values = new float[2000];
        values[0] = reference;
        return DatabaseVector.Create(values);
    }
}
