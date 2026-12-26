using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public partial class RecordSpaceVersionStoreTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Closing waits for the purge that holds pages and lets it do no more")]
    public async Task DisposeAsync_PurgeHoldsPages_ShouldWaitForItsBracketAndEndThePass()
    {
        // Arrange: a pass of three brackets stops inside the first one, which pins the pages it changed.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var storage = new RecordStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        await PopulateAsync(storage, coordinator, 192);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var inside = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int brackets = 0;
        coordinator.VersionStore.PruneBatchApplied = () =>
        {
            brackets++;
            inside.Set();
            resume.Wait(token);
        };
        var pass = DedicatedTestTask.Run(() => { coordinator.RunVersionPurgePass(token); }, token);
        inside.Wait(token);

        // Act
        var close = DedicatedTestTask.Run(() => coordinator.DisposeAsync().AsTask(), token);
        SpinWait.SpinUntil(() => IsClosed(gate) || close.IsCompleted, TimeSpan.FromSeconds(20)).ShouldBeTrue();
        bool waited = !close.IsCompleted;
        resume.Set();
        await close.WaitAsync(token);
        int left = CountRecords(storage);
        storage.Dispose();

        // Assert
        waited.ShouldBeTrue();
        await Should.ThrowAsync<ObjectDisposedException>(() => pass.WaitAsync(token));
        brackets.ShouldBe(1);
        left.ShouldBe(128);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Closing waits for the index prune")]
    public async Task DisposeAsync_IndexPruneRuns_ShouldWaitForItsEnd()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var storage = new RecordStorage();
        using var inside = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        bool ended = false;
        bool endedFirst = false;
        long pruned = 0;
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records, (_, _) =>
        {
            inside.Set();
            resume.Wait(token);
            ended = true;
            return new ValueTask<long>(3);
        });
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        var pass = DedicatedTestTask.Run(() => { pruned = coordinator.RunVersionPurgePass(token); }, token);
        inside.Wait(token);

        // Act
        var close = DedicatedTestTask.Run(async () =>
        {
            await coordinator.DisposeAsync();
            endedFirst = ended;
        }, token);
        SpinWait.SpinUntil(() => IsClosed(gate) || close.IsCompleted, TimeSpan.FromSeconds(20)).ShouldBeTrue();
        resume.Set();
        await close.WaitAsync(token);
        await pass.WaitAsync(token);

        // Assert
        endedFirst.ShouldBeTrue();
        pruned.ShouldBe(3);
    }

    // No pause is in effect here, so an open gate answers at once.
    private static bool IsClosed(TransactionCheckpointInterlock gate)
        => gate.WaitForAdmissionAsync().AsTask().Exception?.InnerException is ObjectDisposedException;
}
