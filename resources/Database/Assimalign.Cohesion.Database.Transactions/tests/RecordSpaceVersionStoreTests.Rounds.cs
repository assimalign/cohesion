using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public partial class RecordSpaceVersionStoreTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A late commit waits for the next round")]
    public async Task ContinueVersionPurge_LateCommit_ShouldWaitForNextRound()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { VersionVisitLimit = 65 };
        await PopulateAsync(storage, coordinator, 67);

        // Act
        long first = coordinator.RunVersionPurgePass(default);
        coordinator.HasVersionPurgeWork.ShouldBeTrue();
        await PopulateAsync(storage, coordinator, 3);
        long second = coordinator.ContinueVersionPurge();

        // Assert
        first.ShouldBe(65);
        second.ShouldBe(2);
        coordinator.HasVersionPurgeWork.ShouldBeFalse();
        CountRecords(storage).ShouldBe(3);
        coordinator.RunVersionPurgePass(default).ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A waiting writer enters between purge brackets")]
    public async Task RunVersionPurgePass_WaitingWriter_ShouldEnterBetweenBrackets()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        await PopulateAsync(storage, coordinator, 10 * 64);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        int batches = 0;
        Task<int>? writer = null;
        coordinator.VersionStore.PruneBatchApplied = () =>
        {
            batches++;
            writer ??= WaitForGateAsync();
        };

        async Task<int> WaitForGateAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { return batches; }
            finally { gate.Release(); }
        }

        // Act
        long removed = coordinator.RunVersionPurgePass(default);

        // Assert: the purge runs already and may pass the writer six times, but not once more.
        (await writer!).ShouldBeInRange(1, 7);
        removed.ShouldBe(10 * 64);
        batches.ShouldBe(10);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A purge that waited for the gate removes several brackets in one hold")]
    public async Task RunVersionPurgePass_WaitedForTheGate_ShouldHoldItForSeveralBrackets()
    {
        // Arrange
        const int brackets = 10;
        int together = 0;
        for (int attempt = 0; attempt < 5 && together < brackets; attempt++)
        {
            using var storage = new RecordStorage();
            await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
            await PopulateAsync(storage, coordinator, brackets * 64);
            var gate = TransactionCheckpointInterlock.ForStorage(storage);
            int batches = 0;
            Task<int>? writer = null;
            coordinator.VersionStore.PruneBatchApplied = () =>
            {
                batches++;
                writer ??= WaitForGateAsync();
            };

            async Task<int> WaitForGateAsync()
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try { return batches; }
                finally { gate.Release(); }
            }

            // Act: the purge may hold the gate for as long as it waits here.
            await gate.WaitAsync();
            var purge = Task.Factory.StartNew(() => coordinator.RunVersionPurgePass(default), TaskCreationOptions.LongRunning);
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, TimeSpan.FromSeconds(60)).ShouldBeTrue();
            Thread.Sleep(100);
            gate.Release();
            (await purge).ShouldBe(brackets * 64);
            together = await writer!;
        }

        // Assert: the writer came with the first bracket and enters after the last. A computer that stops for
        // longer than the hold lets it in before, so one attempt of five is enough.
        together.ShouldBe(brackets);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A bounded visit allocates independently of the backlog")]
    public async Task RunVersionPurgePass_LargeBacklog_ShouldAllocateForOneVisitOnly()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { VersionVisitLimit = 1 };
        await PopulateAsync(storage, coordinator, 8192);
        coordinator.RunVersionPurgePass(default);

        // Act
        long before = GC.GetAllocatedBytesForCurrentThread();
        long removed = coordinator.RunVersionPurgePass(default);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        removed.ShouldBe(1);
        bytes.ShouldBeLessThan(128 * 1024);
        coordinator.VersionStore.PrunableCount.ShouldBe(8190);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - An unreadable record is reported once at round end")]
    public async Task ContinueVersionPurge_UnreadableRecord_ShouldReportOnceAtRoundEnd()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { VersionVisitLimit = 1 };
        var first = await PopulateAsync(storage, coordinator, 2, 8000);
        var slot = Malform(storage, first);

        // Act
        long pruned = coordinator.RunVersionPurgePass(default);
        var failure = Should.Throw<StorageCorruptionException>(() => coordinator.ContinueVersionPurge());
        Restore(storage, first, slot);

        // Assert
        pruned.ShouldBe(0);
        failure.PageId.ShouldBe(first.PageId);
        coordinator.ContinueVersionPurge().ShouldBe(0);
        CountRecords(storage).ShouldBe(1);
        coordinator.RunVersionPurgePass(default).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A failed bracket moves to the back")]
    public async Task ContinueVersionPurge_FailedBracket_ShouldMoveWholeBatchBehindRemainingVersions()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { VersionVisitLimit = 2 };
        var first = await PopulateAsync(storage, coordinator, 3, 8000);
        coordinator.VersionStore.PruneBatchApplied = () => throw new IOException("prune");

        // Act
        Should.Throw<IOException>(() => coordinator.RunVersionPurgePass(default));
        coordinator.VersionStore.PruneBatchApplied = null;
        long remaining = coordinator.ContinueVersionPurge();

        // Assert
        remaining.ShouldBe(1);
        storage.FreeSpaceMap.IsAllocated(first.PageId).ShouldBeTrue();
        CountRecords(storage).ShouldBe(2);
        coordinator.RunVersionPurgePass(default).ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A checkpoint interrupts a visit and preserves the round")]
    public async Task RunVersionPurgePass_CheckpointRequested_ShouldYieldAndContinue()
    {
        // Arrange
        using var storage = new RecordStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        await PopulateAsync(storage, coordinator, 65);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var blocker = storage.BeginTransaction();
        coordinator.VersionStore.PruneBatchApplied = () =>
        {
            storage.CheckpointJournalSize = 1;
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        };

        // Act
        long removed = coordinator.RunVersionPurgePass(default);
        coordinator.VersionStore.PruneBatchApplied = null;
        blocker.Rollback();
        gate.JournalSizeLimit = 0;
        coordinator.Checkpoint(default);

        // Assert
        removed.ShouldBe(64);
        coordinator.HasVersionPurgeWork.ShouldBeTrue();
        coordinator.ContinueVersionPurge().ShouldBe(1);
    }

    private static async Task<(PageId PageId, int SlotIndex)> PopulateAsync(RecordStorage storage,
        TransactionCoordinator coordinator, int count, int size = 64)
    {
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, default);
        var bytes = RecordVersionStamp.WithDeleter(new byte[size], writer.Sequence);
        var first = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            (PageId PageId, int SlotIndex) first = default;
            for (int i = 0; i < count; i++)
            {
                var location = storage.Insert(bracket, bytes);
                coordinator.VersionStore.RecordTombstoned(writer.Sequence, location.PageId, location.SlotIndex);
                if (i == 0) { first = location; }
            }
            return first;
        }, default);
        await coordinator.CommitAsync(writer, default);
        return first;
    }
}
