using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from RootNamespace because every engine runs this contract with its own worker.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - A single full pass starts all visits of a purge round")]
    public async Task VersionPurgeWorker_SeveralVisits_ShouldNeedOneFullPass()
    {
        // Arrange
        var clock = new ManualTimeProvider();
        var builder = CreateBuilder();
        builder.Options.TimeProvider = clock;
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.BuildAsync(default);
        var database = await engine.CreateDatabaseAsync("visits", default);
        var worker = PurgeWorker(engine, database);
        await QueueTombstonesAsync(database.Coordinator, database.DataStorage);
        int full = 0;
        int batches = 0;
        using var done = new ManualResetEventSlim();
        worker.BeforeFullPass = _ => full++;
        OnBatch(database.Coordinator.VersionStore, () => batches++);
        worker.AfterDatabase = (_, _) =>
        {
            if (batches == 3) { done.Set(); }
        };

        // Act
        clock.Advance(worker.Interval);
        engine.UndoDeferredSignal.Set();

        // Assert
        done.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        full.ShouldBe(1);
        batches.ShouldBe(3);
        database.Coordinator.HasVersionPurgeWork.ShouldBeFalse();
        Waiting(database.Coordinator.VersionStore).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A failed continuation owes a full retry and counts toward the offline window")]
    public async Task VersionPurgeWorker_ContinuationFails_ShouldRetryFullPassAndReachOfflineWindow()
    {
        // Arrange
        var clock = new ManualTimeProvider();
        var builder = CreateBuilder();
        builder.Options.TimeProvider = clock;
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        builder.Options.WorkerFailureMinimumPasses = 2;
        builder.Options.WorkerFailureWindow = DatabaseEngineWorker.FailureBackoff;
        await using var engine = await builder.BuildAsync(default);
        var database = await engine.CreateDatabaseAsync("failed", default);
        var worker = PurgeWorker(engine, database);
        await QueueTombstonesAsync(database.Coordinator, database.DataStorage);
        int full = 0;
        worker.BeforeFullPass = _ => full++;
        int visits = 0;
        OnBatch(database.Coordinator.VersionStore, () =>
        {
            if (++visits > 1) { throw new IOException("continuation"); }
        });
        clock.Advance(worker.Interval);
        CheckpointPace.RunSettled(worker, default);

        // Act
        CheckpointPace.RunSettled(worker, default);
        CheckpointPace.RunSettled(worker, default);
        full.ShouldBe(1);
        worker.FailureCount.ShouldBe(1);
        clock.Advance(DatabaseEngineWorker.FailureBackoff);
        CheckpointPace.RunSettled(worker, default);

        // Assert
        full.ShouldBe(2);
        SpinWait.SpinUntil(() => database.IsOffline, TimeSpan.FromSeconds(10)).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - A busy continuation leaves the database online")]
    public async Task VersionPurgeWorker_BusyContinuation_ShouldStayOnlineAndFinishOnRetry()
    {
        // Arrange
        var clock = new ManualTimeProvider();
        var builder = CreateBuilder();
        builder.Options.TimeProvider = clock;
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.BuildAsync(default);
        var database = await engine.CreateDatabaseAsync("busy", default);
        var worker = PurgeWorker(engine, database);
        await QueueTombstonesAsync(database.Coordinator, database.DataStorage);
        int visits = 0;
        OnBatch(database.Coordinator.VersionStore, () =>
        {
            if (++visits > 1) { throw new StorageTransactionException("busy"); }
        });
        clock.Advance(worker.Interval);
        CheckpointPace.RunSettled(worker, default);

        // Act
        CheckpointPace.RunSettled(worker, default);
        visits.ShouldBeGreaterThan(1);
        Waiting(database.Coordinator.VersionStore).ShouldBe(2);
        OnBatch(database.Coordinator.VersionStore, null);
        clock.Advance(DatabaseEngineWorker.FailureBackoff);
        CheckpointPace.RunSettled(worker, default);
        CheckpointPace.RunSettled(worker, default);

        // Assert
        worker.FailureCount.ShouldBe(0);
        database.IsOffline.ShouldBeFalse();
        Waiting(database.Coordinator.VersionStore).ShouldBe(0);
    }

    private static DatabaseVersionPurgeWorker<T> PurgeWorker<T>(DatabaseEngine engine, T database) where T : class
        => engine.Workers.OfType<DatabaseVersionPurgeWorker<T>>().Single();

    // Use the shared version header on a separate owner. No model has to create an index
    // or a catalog object for the purge worker to find three committed versions.
    private static async Task QueueTombstonesAsync(TransactionCoordinator coordinator, Storage.Storage storage)
    {
        SetVisitLimit(coordinator, 1);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, default);
        await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            for (int i = 0; i < 3; i++)
            {
                var record = RecordVersionStamp.WithDeleter(new byte[64], writer.Sequence);
                var (page, slot) = InsertTombstone(storage, bracket, 127, record);
                coordinator.VersionStore.RecordTombstoned(writer.Sequence, page, slot);
            }
            return 0;
        }, default);
        await coordinator.CommitAsync(writer, default);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "InsertRecord")]
    private static extern (PageId, int) InsertTombstone(Storage.Storage storage, StorageTransaction bracket,
        ulong owner, ReadOnlySpan<byte> bytes);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_VersionVisitLimit")]
    private static extern void SetVisitLimit(TransactionCoordinator coordinator, int value);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_PrunableCount")]
    private static extern int Waiting(RecordSpaceVersionStore store);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_PruneBatchApplied")]
    private static extern void OnBatch(RecordSpaceVersionStore store, Action? action);
}
