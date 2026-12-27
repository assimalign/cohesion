using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlWorkerResilienceTests))]
public sealed class MaintenanceCapacityTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Write-back pacing: a stuck-detection timeout collects observations without advancing healthy peers")]
    public async Task Run_StuckDeadlineBeforeWriteBackInterval_ShouldKeepHealthyPeersOnTheirInterval()
    {
        // Arrange: 1.5-second intervals put the four-second stuck deadline between regular ticks.
        await using var engine = SqlDatabaseEngine.Create("stuck-pacing", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromMilliseconds(1_500),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var held = await engine.CreateDatabaseAsync("held");
        await engine.CreateDatabaseAsync("healthy0");
        await engine.CreateDatabaseAsync("healthy1");
        var worker = engine.Workers.OfType<SqlPageWriteBackWorker>().Single();
        using var release = new ManualResetEventSlim();
        var observed = new ConcurrentQueue<DatabaseWorkerPass>();
        worker.BeforeDatabase = current => { if (ReferenceEquals(current, held)) { release.Wait(); } };
        worker.PassCompleted = pass =>
        {
            if (worker.Fault is TimeoutException && !pass.TriggerSignaled
                && pass.TriggerTimeout < worker.Interval) { observed.Enqueue(pass); }
        };
        try
        {
            // Act: wait for a real stuck observation, keeping its I/O held throughout.
            var duration = Stopwatch.StartNew();
            while (observed.IsEmpty && duration.Elapsed < TimeSpan.FromMinutes(1)) { await Task.Delay(5); }

            // Assert: a watchdog wake is not an extra regular write-back interval.
            observed.IsEmpty.ShouldBeFalse();
            var pass = observed.First();
            var healthy = pass.Visits.Where(visit => visit.Database.StartsWith("healthy", StringComparison.Ordinal)).ToArray();
            healthy.Length.ShouldBe(2);
            healthy.ShouldAllBe(visit => !visit.Attempted && visit.Reason == DatabaseWorkerPass.VisitReason.NotDue);
            engine.HasFailingWorker(held.Name).ShouldBeFalse();
        }
        finally { release.Set(); worker.BeforeDatabase = null; worker.PassCompleted = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - WAL fairness: one free production slot serves every healthy database within N passes")]
    public async Task RunIteration_OneFreeSlot_ShouldServeEveryHealthyDatabaseWithinTheirCountOfPasses()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("one-free-slot", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var databases = new SqlDatabase[71];
        for (int index = 0; index < databases.Length; index++) { databases[index] = await engine.CreateDatabaseAsync("db" + index); }
        using var signal = new ManualResetEventSlim();
        using var held = new ManualResetEventSlim();
        using var finite = new ManualResetEventSlim();
        var worker = new SqlWriteAheadFlushWorker(engine, signal);
        await using var lifetime = CheckpointPace.Own(worker);
        var served = new int[8];
        int finished = 0;
        worker.BeforeDatabase = database =>
        {
            int index = Array.IndexOf(databases, database);
            if (index < 63) { held.Wait(); }
            else
            {
                finite.Wait();
                Interlocked.Increment(ref served[index - 63]);
                Interlocked.Increment(ref finished);
            }
        };
        try
        {
            // Act: each pass returns exactly one finite slot while the other 63 stay held.
            for (int pass = 0; pass < served.Length; pass++)
            {
                signal.Reset();
                finite.Reset();
                worker.RunIteration(CancellationToken.None);
                finite.Set();
                // The callback counter precedes the lane's Ended/slot publication.
                // Its completion signal establishes the free-slot premise of the next pass.
                signal.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
                SpinWait.SpinUntil(() => Volatile.Read(ref finished) >= pass + 1, TimeSpan.FromSeconds(30)).ShouldBeTrue();
            }

            // Assert: earlier completed WAL lanes cannot take the free slot again first.
            served.ShouldAllBe(count => count >= 1);
        }
        finally { held.Set(); finite.Set(); worker.WaitForLanes(TimeSpan.FromSeconds(30)).ShouldBeTrue(); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Write-back pacing: completion wakes collect the held database without advancing its healthy peers")]
    public async Task Run_DetachedWriteBackCompletes_ShouldKeepOtherDatabasesOnTheirInterval()
    {
        // Arrange: observe the real pump, for at least six completion/interval races.
        var duration = Stopwatch.StartNew();
        int rounds = 0;
        do
        {
            await using var engine = SqlDatabaseEngine.Create("paced-completion", new SqlDatabaseEngineOptions
            {
                CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromSeconds(1),
                MaintenanceInterval = TimeSpan.FromHours(1),
            });
            var held = await engine.CreateDatabaseAsync("held");
            var peers = new[] { await engine.CreateDatabaseAsync("healthy0"), await engine.CreateDatabaseAsync("healthy1") };
            Dirty(held.DataStorage);
            foreach (var peer in peers) { Dirty(peer.DataStorage); }
            var worker = engine.Workers.OfType<SqlPageWriteBackWorker>().Single();
            using var release = new ManualResetEventSlim();
            var collected = new TaskCompletionSource<(int Healthy, DatabaseWorkerPass Pass, int[] Dirty)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var settled = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            int healthy = 0;
            bool prepared = false;
            // AfterDatabase observes actual due work without forcing idle databases due.
            worker.AfterDatabase = (current, _) =>
            {
                if (ReferenceEquals(current, held)) { release.Wait(); }
                else { Interlocked.Increment(ref healthy); }
            };
            worker.PassCompleted = pass =>
            {
                foreach (var visit in pass.Visits)
                {
                    if (visit.Database.StartsWith("healthy", StringComparison.Ordinal)
                        && visit.Reason == DatabaseWorkerPass.VisitReason.Completed) { settled.Add(visit.Database); }
                }
                if (!prepared && settled.Count == peers.Length)
                {
                    // Both peer lanes have been settled. Owe real new work while the
                    // pump is in this callback, then let only the held lane wake it.
                    foreach (var peer in peers) { Dirty(peer.DataStorage); }
                    prepared = true;
                    release.Set();
                }
                else if (prepared && pass.Visits.Any(visit => visit.Database == "held" && visit.Collected))
                {
                    // Snapshot on the pump: a delayed test continuation may resume
                    // after a later legitimate regular interval has already run.
                    collected.TrySetResult((Volatile.Read(ref healthy), pass,
                        peers.Select(peer => peer.DataStorage.DirtyPageCount).ToArray()));
                }
            };
            try
            {
                // Act: the observer releases and captures the actual completion wake.
                var result = await collected.Task.WaitAsync(TimeSpan.FromSeconds(30));

                // Assert: a completion pass only settles/follows up its completed database.
                worker.PassObserverFailure.ShouldBeNull();
                result.Pass.TriggerSignaled.ShouldBeTrue();
                result.Pass.Visits.Single(visit => visit.Database == "held").Collected.ShouldBeTrue();
                result.Healthy.ShouldBe(2);
                var visits = result.Pass.Visits.Where(visit => visit.Database.StartsWith("healthy", StringComparison.Ordinal)).ToArray();
                visits.Length.ShouldBe(2);
                visits.ShouldAllBe(visit => !visit.Attempted && !visit.Collected && visit.Reason == DatabaseWorkerPass.VisitReason.NotDue);
                result.Dirty.ShouldAllBe(count => count > 0);
                rounds++;
            }
            finally { release.Set(); worker.AfterDatabase = null; worker.PassCompleted = null; }
        }
        while ((duration.Elapsed < TimeSpan.FromMilliseconds(250) || rounds < 6) && duration.Elapsed < TimeSpan.FromSeconds(30));
        rounds.ShouldBeGreaterThanOrEqualTo(6);

        static void Dirty(Assimalign.Cohesion.Database.Storage.Storage storage)
        {
            using var transaction = storage.BeginTransaction();
            using (var page = storage.AllocatePageForWrite(transaction, PageType.Index)) { page.MarkDirty(); }
            transaction.Commit();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Disposal: held I/O stays owned and periodic events name its database and worker")]
    public async Task DisposeAsync_LaneStillRunning_ShouldReportWhileKeepingStorageOpen()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("dispose-lane", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("held");
        var worker = engine.Workers.OfType<SqlPageWriteBackWorker>().Single();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var events = new EventSourceRecorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database"), EventLevel.Warning);
        worker.BeforeDatabase = _ => { entered.Set(); release.Wait(); };
        Task disposal = Task.CompletedTask;
        try
        {
            // Act: the disposal deadline is deliberately unbounded; only reporting is periodic.
            worker.RunIteration(CancellationToken.None);
            entered.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            disposal = DedicatedTestTask.Run(async () => await engine.DisposeAsync());
            var duration = Stopwatch.StartNew();
            while (events.Events.Count(item => item.EventId == 36) < 2 && duration.Elapsed < TimeSpan.FromMinutes(1))
            {
                await Task.Delay(10);
            }

            // Assert
            var waiting = events.Events.Where(item => item.EventId == 36).ToArray();
            waiting.Length.ShouldBeGreaterThanOrEqualTo(2);
            foreach (var item in waiting)
            {
                item.PayloadNames!.ToArray().ShouldBe(new[] { "workerName", "workerKind", "database", "elapsedSeconds" });
                item.Payload![0].ShouldBe(worker.Name);
                item.Payload[1].ShouldBe(nameof(DatabaseEngineWorkerKind.PageWriteBack));
                item.Payload[2].ShouldBe("held");
            }
            events.Events.ShouldNotContain(item => item.EventId == 0);
            disposal.IsCompleted.ShouldBeFalse();
            database.IsClosed.ShouldBeFalse();
        }
        finally { release.Set(); await disposal.WaitAsync(TimeSpan.FromSeconds(30)); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Lane recovery: stuck slots are reclaimed under a hard ceiling of 128 dedicated threads")]
    public void Run_StuckAtProductionCap_ShouldReclaimSlotsWithoutExceedingHardCeiling()
    {
        // Arrange
        using var lanes = new DatabaseWorkerLanes<int>("hard ceiling");
        using var signal = new ManualResetEventSlim(true);
        using var release = new ManualResetEventSlim();
        var keys = Enumerable.Range(0, 129).Select(_ => new object()).ToArray();
        lanes.BeginPass();
        try
        {
            // Act: all admitted operations remain held, including after their slots are reclaimed.
            for (int index = 0; index < 64; index++)
            {
                lanes.Run(keys[index], () => { release.Wait(); return 1; }, signal,
                    TimeSpan.Zero, CancellationToken.None, out _).ShouldBeFalse();
            }
            var duration = Stopwatch.StartNew();
            int admitted = 64;
            do
            {
                lanes.BeginPass();
                if (!lanes.IsSaturated)
                {
                    lanes.Run(keys[admitted], () => { release.Wait(); return 1; }, signal,
                        TimeSpan.Zero, CancellationToken.None, out _).ShouldBeFalse();
                    if (lanes.IsRunning(keys[admitted])) { admitted++; }
                }
                Thread.Sleep(5);
            }
            while (admitted < 128 && duration.Elapsed < TimeSpan.FromMinutes(1));
            admitted.ShouldBe(128);
            lanes.Run(keys[128], static () => 1, signal, TimeSpan.Zero, CancellationToken.None, out _).ShouldBeFalse();

            // Assert
            lanes.RunnerCount.ShouldBe(128);
            lanes.Collect(keys[128], out _).ShouldBe(DatabaseWorkerLanes<int>.LaneState.Idle);
        }
        finally { release.Set(); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Idle workers: an unobserved idle visit allocates nothing and dispatches no lane")]
    [InlineData(DatabaseEngineWorkerKind.PageWriteBack)]
    [InlineData(DatabaseEngineWorkerKind.WriteAheadFlush)]
    [InlineData(DatabaseEngineWorkerKind.VersionPurge)]
    [InlineData(DatabaseEngineWorkerKind.IndexMaintenance)]
    public async Task RunIteration_IdleDatabase_ShouldAllocateNothingPerWorkerKind(DatabaseEngineWorkerKind kind)
    {
        // Arrange: the checkpoint allocation regression lives in CheckpointPassObservationTests.
        await using var engine = SqlDatabaseEngine.Create("idle-cost", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("idle");
        database.Coordinator.Checkpoint();
        var worker = engine.Workers.Single(current => current.Kind == kind);
        for (int pass = 0; pass < 100; pass++) { worker.RunIteration(CancellationToken.None); }

        // Act: the fewest bytes of up to ten rounds. A visit that allocates does so in every round,
        // while the runtime allocates once for a lock at which this thread meets the worker's own.
        long allocated = long.MaxValue;
        for (int round = 0; round < 10 && allocated != 0; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int pass = 0; pass < 1_000; pass++) { worker.RunIteration(CancellationToken.None); }
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Assert
        allocated.ShouldBe(0);
        worker.Fault.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - WAL capacity: one held and 63 finite lanes cannot starve database 65")]
    public async Task RunIteration_ProductionCapWithFiniteLanes_ShouldRotateAdmission()
    {
        // Arrange: the actual SQL flusher, with finite work held until each pass returns.
        await using var engine = SqlDatabaseEngine.Create("fair-cap", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
        });
        var databases = new SqlDatabase[65];
        for (int index = 0; index < databases.Length; index++) { databases[index] = await engine.CreateDatabaseAsync("db" + index); }
        using var signal = new ManualResetEventSlim();
        using var held = new ManualResetEventSlim();
        using var finite = new ManualResetEventSlim();
        var worker = new SqlWriteAheadFlushWorker(engine, signal);
        var lanes = LaneObservation<DatabaseWriteResult>.GetLanes(worker);
        int finiteCompleted = 0;
        int healthyVisits = 0;
        worker.BeforeDatabase = database =>
        {
            int index = Array.IndexOf(databases, database);
            if (index == 0) { held.Wait(); }
            else if (index == 64) { Interlocked.Increment(ref healthyVisits); }
            else { finite.Wait(); Interlocked.Increment(ref finiteCompleted); }
        };
        int servedBySecondPass = 0;
        try
        {
            // Act: repeat the 16-pass probe; every finite batch returns capacity.
            for (int pass = 0; pass < 16; pass++)
            {
                finite.Reset();
                int started = Volatile.Read(ref finiteCompleted);
                worker.RunIteration(CancellationToken.None);
                finite.Set();
                // A callback can finish before its runner publishes Ended and returns the slot.
                // Reset before inspecting lane state so even a coalesced completion wakes this wait.
                while (true)
                {
                    signal.Reset();
                    if (!databases.Skip(1).Any(database => lanes.IsRunning(database.DataStorage))) { break; }
                    signal.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
                }
                (Volatile.Read(ref finiteCompleted) - started).ShouldBeGreaterThanOrEqualTo(62);
                if (pass == 1) { servedBySecondPass = healthyVisits; }
            }
            // Assert: late-commit rechecks cannot consume the same 64 slots forever.
            servedBySecondPass.ShouldBeGreaterThan(0);
            healthyVisits.ShouldBeGreaterThan(0);
            finiteCompleted.ShouldBeGreaterThanOrEqualTo(16 * 62);
        }
        finally
        {
            held.Set(); finite.Set();
            worker.WaitForLanes(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            await SqlDatabaseEngine.ReleaseRefusedWorkerAsync(worker);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Capacity: 70 hung databases leave all 30 healthy databases maintained and report saturation")]
    [InlineData(DatabaseEngineWorkerKind.Checkpoint)]
    [InlineData(DatabaseEngineWorkerKind.PageWriteBack)]
    [InlineData(DatabaseEngineWorkerKind.VersionPurge)]
    public async Task RunIteration_SeventyHungThirtyHealthy_ShouldMaintainEveryHealthyDatabase(DatabaseEngineWorkerKind kind)
    {
        // Arrange: real engine workers and storage, with a held device/apply surrogate.
        var clock = new ManualTimeProvider();
        await using var engine = SqlDatabaseEngine.Create("recover-cap", new SqlDatabaseEngineOptions
        {
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1), TimeProvider = clock,
            WorkerFailureMinimumPasses = 1, WorkerFailureWindow = TimeSpan.FromSeconds(1),
        });
        using var held = new ManualResetEventSlim();
        var worker = engine.Workers.Single(current => current.Kind == kind);
        var checkpoint = engine.Workers.OfType<SqlCheckpointWorker>().Single();
        var write = engine.Workers.OfType<SqlPageWriteBackWorker>().Single();
        var purge = engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
        var completed = new ConcurrentDictionary<string, bool>();
        var hung = new ConcurrentDictionary<SqlDatabase, bool>();
        int reached = 0;
        // A pass begins behind the database that was served last, which differs from run to run. The first seventy
        // databases that it reaches hang, so they take all lanes before a healthy one has its turn.
        void Hold(SqlDatabase database)
        {
            if (hung.GetOrAdd(database, _ => Interlocked.Increment(ref reached) <= 70))
            {
                if (kind == DatabaseEngineWorkerKind.Checkpoint) { engine.CheckpointNeededSignal.Set(); }
                held.Wait();
            }
        }
        // The write-back begins the next work in the visit that collects a slow one. The reason of the visit belongs
        // to that next work, and only the units show that pages were written.
        void Observe(DatabaseWorkerPass pass)
        {
            foreach (var visit in pass.Visits.Where(visit => kind == DatabaseEngineWorkerKind.Checkpoint
                ? visit.Reason == DatabaseWorkerPass.VisitReason.Completed : visit.WorkUnits > 0))
            {
                completed.TryAdd(visit.Database, true);
            }
        }
        // The version purge has passes of its own while the databases are created, and a pass takes its observer when
        // it begins. So the observer comes first, or a full pass could serve healthy databases unseen.
        if (kind == DatabaseEngineWorkerKind.VersionPurge) { purge.PassCompleted = Observe; }
        var databases = new SqlDatabase[100];
        for (int index = 0; index < databases.Length; index++)
        {
            var database = databases[index] = await engine.CreateDatabaseAsync("db" + index);
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE t (id INT)");
            await session.ExecuteAsync("INSERT INTO t VALUES (1)");
            database.DataStorage.OnCheckpointNeeded = null;
        }
        using var events = new EventSourceRecorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database"), EventLevel.Warning);
        if (kind == DatabaseEngineWorkerKind.Checkpoint)
        {
            checkpoint.BeforeCheckpoint = Hold;
            checkpoint.PassCompleted = Observe;
            // Make the journals due by size. Advancing the clock would also schedule
            // index pruning, whose gate release can run a checkpoint ahead of this worker.
            foreach (var database in databases) { database.DataStorage.CheckpointJournalSize = 1; }
        }
        else
        {
            if (kind == DatabaseEngineWorkerKind.PageWriteBack) { write.BeforeDatabase = Hold; write.PassCompleted = Observe; }
            if (kind == DatabaseEngineWorkerKind.VersionPurge) { purge.BeforeDatabase = Hold; }
            clock.Advance(TimeSpan.FromHours(1));
        }
        var duration = Stopwatch.StartNew();
        try
        {
            // Act: capacity must be reclaimed without releasing any of the hung lanes.
            do { worker.RunIteration(CancellationToken.None); await Task.Delay(10); }
            while (completed.Count < 30 && duration.Elapsed < TimeSpan.FromMinutes(1));

            // Assert: every healthy database makes real worker progress and stays available.
            completed.Count.ShouldBe(30);
            hung.Values.Count(isHung => isHung).ShouldBeGreaterThanOrEqualTo(64);
            worker.FailureCount.ShouldBeGreaterThan(0);
            worker.Fault.ShouldNotBeNull();
            engine.State.ShouldBe(EngineState.Faulted);
            foreach (string reason in new[] { "capacity", "stuck" })
            {
                events.Events.Any(item => item.EventId == 35 && item.Payload![0]!.Equals(worker.Name)
                    && item.Payload[2] is string name && name.StartsWith("db", StringComparison.Ordinal)
                    && item.Payload[3]!.Equals(reason)).ShouldBeTrue();
            }
            events.Events.ShouldNotContain(item => item.EventId == 0);
            foreach (var database in databases) { engine.HasFailingWorker(database.Name).ShouldBeFalse(); }
            engine.OfflineDatabases.ShouldBeEmpty();
        }
        finally
        {
            held.Set();
            checkpoint.BeforeCheckpoint = null; write.BeforeDatabase = null; purge.BeforeDatabase = null;
            checkpoint.PassCompleted = null; write.PassCompleted = null; purge.PassCompleted = null;
        }
    }

    private static class LaneObservation<TResult>
    {
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Lanes")]
        internal static extern DatabaseWorkerLanes<TResult> GetLanes(DatabaseLaneWorker<TResult> worker);
    }
}
