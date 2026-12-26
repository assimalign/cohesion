using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

// Deviates from RootNamespace because each model with B+Trees supplies its own index operations.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    private const int rangeSize = 240;

    private static async Task CheckIndexWorkerAsync<T>(string scenario, Func<T, Task> seed,
        Func<T, TransactionSnapshot, (BTreeIndex Tree, ulong Owner, BTreePruneQueue Queue)> find,
        Func<T, Task> delete, Func<T, Task>? drop) where T : DatabaseInstance
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var clock = new ManualTimeProvider();
            var builder = CreateBuilder();
            builder.Options.TimeProvider = clock;
            builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
            builder.Options.RootPath = root;
            await using var engine = await builder.BuildAsync(default);
            var database = await engine.CreateDatabaseAsync("maintenance", default);
            var worker = engine.Workers.OfType<DatabaseMaintenanceWorker<T, DatabaseWriteResult>>()
                .Single(item => item.Kind == DatabaseEngineWorkerKind.IndexMaintenance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            T target = (T)(DatabaseInstance)database;
            await seed(target);
            var pin = await database.Coordinator.BeginSnapshotPinAsync(token);
            var (tree, owner, queue) = find(target, pin.Snapshot);
            int pages = database.DataStorage.GetOwnerIndexPageCount(owner);
            pages.ShouldBeGreaterThan(4);

            // Act
            await delete(target);
            queue.Count.ShouldBeGreaterThan(0);
            queue.HasWork.ShouldBeFalse();
            int seen = 0;
            await using (var cursor = tree.OpenCursor(pin.Snapshot, IndexKeyRange.All, cancellationToken: token))
            {
                while (await cursor.MoveNextAsync()) { seen++; }
            }
            seen.ShouldBe(rangeSize);
            database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(pages);

            // Assert
            if (scenario == "drop")
            {
                await drop!(target);
                await database.Coordinator.RollbackAsync(pin, token);
                SpinWait.SpinUntil(() => queue.Count == 0, TimeSpan.FromSeconds(10)).ShouldBeTrue();
                worker.FailureCount.ShouldBe(0);
                database.IsOffline.ShouldBeFalse();
            }
            else if (scenario == "reopen")
            {
                // Hold the lane through close so the in-memory hints cannot do the work.
                using var release = new ManualResetEventSlim();
                worker.BeforeDatabase = _ => release.Wait(token);
                try
                {
                    await database.Coordinator.RollbackAsync(pin, token);
                    await database.DisposeAsync();
                }
                finally
                {
                    worker.BeforeDatabase = null;
                    release.Set();
                    worker.WaitForLanes(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                }
                var again = await engine.OpenDatabaseAsync("maintenance", token);
                again.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(pages);
                clock.Advance(builder.Options.MaintenanceInterval);
                CheckpointPace.RunSettled(PurgeWorker(engine, again), token);
                SpinWait.SpinUntil(() => again.DataStorage.GetOwnerIndexPageCount(owner) <= 3,
                    TimeSpan.FromSeconds(10)).ShouldBeTrue();
            }
            else
            {
                await database.Coordinator.RollbackAsync(pin, token);
                SpinWait.SpinUntil(() => database.DataStorage.GetOwnerIndexPageCount(owner) <= 3,
                    TimeSpan.FromSeconds(10)).ShouldBeTrue();
                worker.FailureCount.ShouldBe(0);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // The clock stands still, so the purge pass never runs. What goes away is the worker's doing.
    private static async Task CheckIndexSweepAsync<T>(Func<T, Task> seed, Func<T, BTreePruneQueue> findQueue,
        Func<T, Task> delete, Func<T, Task<long>> countLeft) where T : DatabaseInstance
    {
        // Arrange
        var builder = CreateBuilder();
        builder.Options.TimeProvider = new ManualTimeProvider();
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.BuildAsync(default);
        var database = await engine.CreateDatabaseAsync("sweep", default);
        var worker = engine.Workers.OfType<DatabaseMaintenanceWorker<T, DatabaseWriteResult>>()
            .Single(item => item.Kind == DatabaseEngineWorkerKind.IndexMaintenance);
        T target = (T)(DatabaseInstance)database;
        await seed(target);
        var queue = findQueue(target);
        var pin = await database.Coordinator.BeginSnapshotPinAsync(default);

        // Act: the snapshot can read every deleted entry until it ends.
        await delete(target);
        queue.Count.ShouldBeGreaterThan(0);
        queue.HasWork.ShouldBeFalse();
        await database.Coordinator.RollbackAsync(pin, default);

        // Assert
        SpinWait.SpinUntil(() => queue.Count == 0, TimeSpan.FromSeconds(30)).ShouldBeTrue();
        worker.WaitForLanes(TimeSpan.FromSeconds(10)).ShouldBeTrue();
        worker.FailureCount.ShouldBe(0);
        (await countLeft(target)).ShouldBe(0);
    }

    private static async Task CheckIndexFailureAsync<T>() where T : DatabaseInstance
    {
        // Arrange
        var clock = new ManualTimeProvider();
        var builder = CreateBuilder();
        builder.Options.TimeProvider = clock;
        builder.Options.WorkerFailureWindow = TimeSpan.FromSeconds(1);
        builder.Options.WorkerFailureMinimumPasses = 1;
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.BuildAsync(default);
        var database = await engine.CreateDatabaseAsync("failure", default);
        var worker = engine.Workers.OfType<DatabaseMaintenanceWorker<T, DatabaseWriteResult>>()
            .Single(item => item.Kind == DatabaseEngineWorkerKind.IndexMaintenance);
        worker.BeforeDatabase = _ => throw new IOException("leaf");

        // Act
        CheckpointPace.RunSettled(worker, default);
        clock.Advance(TimeSpan.FromMinutes(1));
        bool repeated = SpinWait.SpinUntil(() =>
        {
            CheckpointPace.RunSettled(worker, default);
            return worker.FailureCount >= 2;
        }, TimeSpan.FromSeconds(10));

        // Assert
        repeated.ShouldBeTrue();
        database.IsOffline.ShouldBeFalse();
        await WriteDataAsync(database);
        (await ReadDataAsync(database)).ShouldBe(7);
    }
}
