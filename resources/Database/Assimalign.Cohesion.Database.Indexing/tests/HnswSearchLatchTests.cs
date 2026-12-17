using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswSearchLatchTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: search holds the root latch across layers before a dead routing slot can be reused")]
    public async Task Search_PausedBetweenLayers_ShouldFinishBeforeRepairReusesItsEntryPoint()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        ulong promoted = Enumerable.Range(1, 1024).Select(i => (ulong)i).First(i => HnswGraph.AssignLevel(i, 16) > 0);
        using (var seed = harness.Storage.BeginTransaction())
        {
            await index.InsertAsync(seed, PostingTestModel.View(10), promoted, query);
            await index.InsertAsync(seed, PostingTestModel.View(10), 23, HnswTestModel.Point(2));
            seed.Commit();
        }
        long oldHead = index.Pages.ReadHead().Entry;
        using (var deletion = harness.Storage.BeginTransaction())
        {
            await index.DeleteAsync(deletion, PostingTestModel.View(20), promoted);
            deletion.Commit();
        }

        using var paused = new ManualResetEventSlim();
        using var purging = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        index.Pages.BetweenSearchLayersForTest = () =>
        {
            // The shared hold belongs to this thread: an attempted upgrade of
            // this non-recursive latch is deterministically refused.
            Should.Throw<LockRecursionException>(() =>
            {
                index.Latch.EnterWrite();
                index.Latch.ExitWrite();
            });
            paused.Set();
            resume.Wait(timeout.Token);
        };
        var reading = DedicatedTestTask.Run(() =>
            index.Search(PostingTestModel.View(0, 30), query, 2, cancellationToken: timeout.Token).ToArray());
        paused.Wait(timeout.Token);
        Thread? purgeThread = null;
        var maintenance = DedicatedTestTask.Run(async () =>
        {
            purgeThread = Thread.CurrentThread;
            purging.Set();
            (await harness.IndexManager.PruneAsync(new(21), timeout.Token)).ShouldBe(1);
            using var insert = harness.Storage.BeginTransaction();
            await index.InsertAsync(insert, PostingTestModel.View(30), 700, query);
            insert.Commit();
        });
        try
        {
            purging.Wait(timeout.Token);
            // PruneAsync acquires the graph latch synchronously on this dedicated
            // thread. Wait until the competing writer has actually parked there.
            SpinWait.SpinUntil(() => (purgeThread!.ThreadState & ThreadState.WaitSleepJoin) != 0
                || maintenance.IsCompleted, TimeSpan.FromSeconds(10)).ShouldBeTrue();
            maintenance.IsCompleted.ShouldBeFalse();
        }
        finally { resume.Set(); }
        (await reading.WaitAsync(timeout.Token)).ShouldBe(new VectorMatch[] { new(23, 2) });
        await maintenance.WaitAsync(timeout.Token);
        index.Pages.ReadLatest(700).ShouldBe(oldHead);
        index.Search(PostingTestModel.View(), query, 1).Span[0].ShouldBe(new VectorMatch(700, 0));
    }
}
