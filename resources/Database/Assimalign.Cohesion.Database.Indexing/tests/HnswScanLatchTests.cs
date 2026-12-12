using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswScanLatchTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: either scan token cancels a resumed step waiting on a writer")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadBatchAsync_WaitingForWriter_ShouldCancelBeforeWriterReleasesLatch(bool cancelOpening)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        using (var tx = harness.Storage.BeginTransaction())
        {
            for (int i = 0; i < 128; i++)
            { await graph.InsertAsync(tx, PostingTestModel.View(10), (ulong)i, HnswTestModel.Point(i)); }
            tx.Commit();
        }

        using var opening = new CancellationTokenSource();
        using var reading = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var scan = graph.OpenScan(PostingTestModel.View(), HnswTestModel.Point(64),
            efSearch: 2, cancellationToken: opening.Token);
        (await scan.ReadBatchAsync(1)).Length.ShouldBe(1);

        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var resuming = new ManualResetEventSlim();
        var writer = DedicatedTestTask.Run(() =>
        {
            graph.Latch.EnterWrite();
            try
            {
                // A ranked pair has no page dependency. On this thread any
                // attempt to take the non-recursive read latch would fail.
                scan.ReadBatchAsync(1).GetAwaiter().GetResult().Length.ShouldBe(1);
                scan.Steps.ShouldBe(1);
                acquired.Set();
                release.Wait(timeout.Token);
            }
            finally { graph.Latch.ExitWrite(); }
        });
        try
        {
            acquired.Wait(timeout.Token);
            Thread? scanThread = null;
            var resumed = DedicatedTestTask.Run(async () =>
            {
                scanThread = Thread.CurrentThread;
                resuming.Set();
                return await scan.ReadBatchAsync(1, reading.Token);
            });
            resuming.Wait(timeout.Token);
            SpinWait.SpinUntil(() => (scanThread!.ThreadState & ThreadState.WaitSleepJoin) != 0 ||
                resumed.IsCompleted, TimeSpan.FromSeconds(10)).ShouldBeTrue();
            resumed.IsCompleted.ShouldBeFalse();
            (cancelOpening ? opening : reading).Cancel();
            await Should.ThrowAsync<OperationCanceledException>(async () => await resumed.WaitAsync(timeout.Token));
        }
        finally { release.Set(); await writer.WaitAsync(timeout.Token); }
        await Should.ThrowAsync<ObjectDisposedException>(async () => await scan.ReadBatchAsync(1));
    }
}
