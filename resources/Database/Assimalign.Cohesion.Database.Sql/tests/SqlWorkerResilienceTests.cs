using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Tests;

using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// The SQL engine's background workers under device faults that fire on their own threads
/// (#1268): a checkpoint or page write-back whose page writes fail is reported while the fault
/// lasts, retried after the worker's backoff, and recovers when the fault clears, while the
/// engine's other database keeps its work; a failed group-commit drain (#1252) or fsync and a
/// failed header slot write take only their database offline, and every later operation on it is
/// refused with CS04004 while nothing more is written to it. Before #1268 the first page write
/// failure ended the checkpoint worker for good, and a failed header write left the database
/// accepting commits whose journal no checkpoint could truncate.
/// </summary>
[CollectionDefinition(nameof(SqlWorkerResilienceTests), DisableParallelization = true)]
[Collection(nameof(SqlWorkerResilienceTests))]
public sealed class SqlWorkerResilienceTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A delayed failed lane still counts toward the ordinary offline window (#1283)")]
    public async Task CheckpointWorker_PauseRecoveredBeforeLaneSettlement_ShouldCountTheFailure()
    {
        // Arrange: first establish an operational failure below the pause threshold.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var clock = new ManualTimeProvider();
        var options = Options(new FaultInjectingJournalSqlStorageStrategy());
        options.TimeProvider = clock; options.WorkerFailureMinimumPasses = 2;
        options.WorkerFailureWindow = DatabaseEngine.DefaultWorkerFailureWindow;
        options.PageWriteBackInterval = TimeSpan.FromMilliseconds(20);
        await using var engine = SqlDatabaseEngine.Create("stale-pause-failure", options);
        var database = await CreateAsync(engine, failingDatabaseName);
        await InsertAsync(database, 0, 1);
        var worker = (SqlCheckpointWorker)WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        worker.PassCompleted = _ => { if (worker.FailureCount >= 2) { settled.TrySetResult(); } };
        worker.BeforeCheckpoint = _ =>
        {
            int call = Interlocked.Increment(ref calls);
            if (call == 2) { entered.Set(); release.Wait(guard.Token); }
            if (call <= 2) { throw new IOException("checkpoint attempt refusal"); }
        };
        database.DataStorage.CheckpointJournalSize = 1;
        try
        {
            while (worker.FailureCount == 0) { await Task.Delay(1, guard.Token); }
            var gate = Assimalign.Cohesion.Database.Transactions.TransactionCheckpointInterlock.ForStorage(database.DataStorage);
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
            clock.Advance(DatabaseEngine.DefaultWorkerFailureWindow);
            entered.Wait(guard.Token);
            // Act: recover the real checkpoint before the blocked failing lane returns to its pump.
            database.Coordinator.Checkpoint(guard.Token);
            gate.IsAdmissionPaused.ShouldBeFalse();
            release.Set();
            await settled.Task.WaitAsync(guard.Token);
            // Assert: settlement counts the failure even though admission recovered meanwhile.
            (await Eventually(() => database.IsOffline)).ShouldBeTrue();
            engine.GetOfflineError(failingDatabaseName).ShouldNotBeNull().Cause.ShouldBe(StorageOfflineCause.CheckpointFailures);
        }
        finally { release.Set(); worker.BeforeCheckpoint = null; worker.PassCompleted = null; }
    }

    private const string failingDatabaseName = "sql-worker-resilience-failing";
    private const string healthyDatabaseName = "sql-worker-resilience-healthy";
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Workers: failed provisional flushes reach construction without faulting the worker")]
    [InlineData(DeviceFault.JournalWrite)]
    [InlineData(DeviceFault.JournalFlush)]
    public async Task WriteAheadFlushWorker_ProvisionalFlushFails_ShouldKeepServingAfterFailedConstruction(DeviceFault fault)
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.Durability = StorageCommitDurability.Grouped;
        options.GroupCommitWindow = TimeSpan.FromSeconds(10);
        using var commits = new GroupCommitRecorder();
        await using var engine = SqlDatabaseEngine.Create("provisional-engine", options);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.WriteAheadFlush);
        var faults = strategy.Faults(failingDatabaseName);
        faults.SwitchOn(fault);

        // Act: the constructor receives the failed flush and disposes the provisional storage.
        try
        {
            var failure = await Record.ExceptionAsync(async () => await engine.CreateDatabaseAsync(failingDatabaseName));
            StorageOfflineException.Find(failure.ShouldNotBeNull()).ShouldNotBeNull();
        }
        finally
        {
            faults.Clear();
        }
        await engine.CreateDatabaseAsync(healthyDatabaseName);

        // Assert: the worker survives the stale snapshot and serves the next construction.
        (await Eventually(() => commits.FlushCount(healthyDatabaseName) > 0)).ShouldBeTrue();
        commits.MissedCount(healthyDatabaseName).ShouldBe(0);
        worker.FailureCount.ShouldBe(0);
        worker.Fault.ShouldBeNull();
        engine.GetStorageSnapshot().Length.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: a failed construction leaves the storage of another one to the flush worker")]
    public async Task WriteAheadFlushWorker_AnotherConstructionFails_ShouldKeepServingTheFirst()
    {
        // Arrange: the first database stays under construction while its journal flush hangs.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.Durability = StorageCommitDurability.Grouped;
        options.GroupCommitWindow = TimeSpan.FromSeconds(10);
        using var commits = new GroupCommitRecorder();
        await using var engine = SqlDatabaseEngine.Create("provisional-engine", options);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.WriteAheadFlush);
        var healthy = strategy.Faults(healthyDatabaseName);
        var failing = strategy.Faults(failingDatabaseName);
        healthy.StallJournalFlushes();
        failing.SwitchOn(DeviceFault.JournalFlush);
        var create = DedicatedTestTask.Run(async () => await engine.CreateDatabaseAsync(healthyDatabaseName));
        bool listed;

        // Act
        try
        {
            (await Eventually(() => healthy.StalledJournalFlushes > 0)).ShouldBeTrue();
            var failure = await Record.ExceptionAsync(async () => await engine.CreateDatabaseAsync(failingDatabaseName));
            StorageOfflineException.Find(failure.ShouldNotBeNull()).ShouldNotBeNull();
            listed = engine.GetStorageSnapshot().Length == 1;
        }
        finally
        {
            failing.Clear();
            healthy.ReleaseJournalFlushes();
        }
        await create.WaitAsync(_timeout);

        // Assert
        listed.ShouldBeTrue();
        (await Eventually(() => commits.FlushCount(healthyDatabaseName) > 0)).ShouldBeTrue();
        commits.MissedCount(healthyDatabaseName).ShouldBe(0);
        worker.FailureCount.ShouldBe(0);
        engine.GetStorageSnapshot().Length.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: grouped create and reopen commits are flushed before publication")]
    public async Task WriteAheadFlushWorker_ProvisionalDatabases_ShouldFlushCreateAndOpenBeforeSelfHelp()
    {
        // Arrange: the database is registered only once the commits of its construction finish.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.Durability = StorageCommitDurability.Grouped;
        options.GroupCommitWindow = TimeSpan.FromSeconds(10);
        using var commits = new GroupCommitRecorder();
        await using var engine = SqlDatabaseEngine.Create("provisional-engine", options);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.WriteAheadFlush);
        var duration = Stopwatch.StartNew();
        int creates = 0;
        int opens = 0;

        // Act: repeat until both publication races have run, for at least a quarter second.
        do
        {
            string name = "sql-worker-resilience-provisional-" + creates;
            var database = await engine.CreateDatabaseAsync(name);
            (await Eventually(() => commits.FlushCount(name) > 0)).ShouldBeTrue();
            creates++;

            // Leave an unproven logical writer, so reopen must commit a recovery scrub.
            // A clean reopen may need no grouped commit and would prove nothing about the worker.
            var storage = database.DataStorage;
            storage.WriteAheadJournal.AppendBegin(storage.ReserveTransactionSequence());
            storage.WriteAheadJournal.Flush(forceDurable: true);
            storage.TakeOffline(StorageOfflineCause.RecoveryInterrupted,
                "Simulated power loss before transaction end.", new IOException("Simulated unfinished writer."));
            await database.DisposeAsync();
            int beforeOpen = commits.FlushCount(name);
            var reopened = await engine.OpenDatabaseAsync(name);
            (await Eventually(() => commits.FlushCount(name) > beforeOpen)).ShouldBeTrue();
            commits.MissedCount(name).ShouldBe(0);
            opens++;
            await reopened.DisposeAsync();
        }
        while ((duration.Elapsed < TimeSpan.FromMilliseconds(250) || creates < 3 || opens < 3)
            && duration.Elapsed < _timeout);

        // Assert
        creates.ShouldBeGreaterThanOrEqualTo(3);
        opens.ShouldBe(creates);
        worker.FailureCount.ShouldBe(0);
        worker.Fault.ShouldBeNull();
        engine.GetStorageSnapshot().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Workers: a checkpoint whose page writes fail is retried after a backoff, and recovers when the fault clears")]
    public async Task CheckpointWorker_PageWritesFail_ShouldRetryAndRecoverWhileOtherDatabasesCheckpoint()
    {
        // Arrange: the checkpointer looks every 100 ms; nothing else writes pages back.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100)));
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var workers = engine.Workers.ToArray();
        var faults = strategy.Faults(failingDatabaseName);

        // Act: every data page write of one database fails while its journal is due.
        faults.FailPageWrites = true;
        var during = Stopwatch.StartNew();
        await InsertAsync(failing, 100, 20);
        bool retried = await Eventually(() => worker.ConsecutiveFailures >= 2);
        var stateDuringTheFault = engine.State;
        var fault = worker.Fault;

        // The other database's checkpoints go on meanwhile.
        await InsertAsync(healthy, 100, 20);
        long healthyWritten = healthy.DataStorage.JournalLength;
        bool healthyCheckpointed = await Eventually(() => healthy.DataStorage.JournalLength < healthyWritten);
        long failedPasses = worker.FailureCount;
        var elapsed = during.Elapsed;
        long failingJournal = failing.DataStorage.JournalLength;

        faults.FailPageWrites = false;
        bool recovered = await Eventually(() => engine.State == EngineState.Running && failing.DataStorage.JournalLength < failingJournal);

        // Assert: reported while it lasted, retried no faster than the backoff allows, and the
        // worker, not a replacement, completed the checkpoint once the fault cleared.
        retried.ShouldBeTrue();
        stateDuringTheFault.ShouldBe(EngineState.Faulted);
        Mentions(fault, "Injected page write failure").ShouldBeTrue(fault?.ToString());
        healthyCheckpointed.ShouldBeTrue();
        ((double)failedPasses).ShouldBeLessThanOrEqualTo(elapsed / DatabaseEngineWorker.FailureBackoff + 2);
        recovered.ShouldBeTrue();
        worker.Fault.ShouldBeNull();
        worker.ConsecutiveFailures.ShouldBe(0);
        engine.Workers.ShouldBe(workers);
        engine.OfflineDatabases.ShouldBeEmpty();
        (await CountAsync(failing)).ShouldBe(20);
    }

    /// <summary>
    /// Every pass visits the healthy database while another database fails and backs off.
    /// Requested waits and due-state evidence distinguish a database backoff from a pump or lane
    /// slowdown; completed worker visits prove progress independently of statement checkpoints (#1284).
    /// </summary>
    /// <param name="observerPauseMilliseconds">Injected scheduler delay in the trigger observer.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Workers: a failing database leaves every healthy pass unthrottled")]
    [InlineData(0)]
    [InlineData(150)]
    public async Task CheckpointWorker_OneDatabaseKeepsFailing_ShouldKeepTheOthersAtFullPace(int observerPauseMilliseconds)
    {
        // Arrange: observe the actual engine pump and its database lanes, without changing waits.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100));
        options.CheckpointJournalSize = paceJournalSize;
        await using var engine = SqlDatabaseEngine.Create("pace-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = (SqlCheckpointWorker)WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        // Act / Assert: all five engines use the same per-visit progress proof.
        await CheckpointPace.VerifyAsync(worker, engine.CheckpointNeededSignal, failing.DataStorage, healthy.DataStorage,
            failingDatabaseName, healthyDatabaseName, strategy.Faults(failingDatabaseName),
            id => InsertAsync(failing, id, 10), id => InsertAsync(healthy, id, 10), paceJournalSize, observerPauseMilliseconds);
    }

    /// <summary>
    /// One database's checkpoint that hangs in a durable flush of its data file — an fsync its
    /// device does not answer — must not hold back the checkpoints of the engine's other databases.
    /// Before the checkpoint lanes, the worker visited the databases one by one on its own thread, so
    /// the hung fsync stopped every checkpoint of the engine until it returned: a device that took
    /// seconds to answer, or to fail, stalled every other database's journal truncation for as long.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Workers: a database whose checkpoint fsync hangs does not hold back the other database's checkpoints")]
    [InlineData(0)]
    [InlineData(6000)]
    public async Task CheckpointWorker_OneDatabaseFsyncHangs_ShouldKeepCheckpointingTheOthers(int producerPauseMilliseconds)
    {
        // Arrange: checkpoints by journal size; nothing else writes pages back.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.CheckpointJournalSize = paceJournalSize;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var stalled = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var stalledFaults = strategy.Faults(failingDatabaseName);
        var healthyFaults = strategy.Faults(healthyDatabaseName);

        try
        {
            // The stalled database's journal grows past the size with its trigger off, so no
            // statement takes its checkpoint over: the worker runs it, and hangs in its data fsync.
            stalled.DataStorage.CheckpointJournalSize = 0;
            for (int id = 0; stalled.DataStorage.JournalLength < paceJournalSize; id += 10)
            {
                await InsertAsync(stalled, id, 10);
            }

            stalledFaults.StallDataFlushes();
            stalled.DataStorage.CheckpointJournalSize = paceJournalSize;
            bool hung = await Eventually(() => stalledFaults.StalledDataFlushes > 0);
            long stalledJournal = stalled.DataStorage.JournalLength;

            // Act: while the fsync hangs, the healthy database's journal passes the size again and again.
            long checkpoints = healthyFaults.HeaderWrites;
            var watch = Stopwatch.StartNew();
            // Simulate descheduling after observation starts, before producing due work.
            await Task.Delay(producerPauseMilliseconds);
            for (int id = 0; healthyFaults.HeaderWrites - checkpoints < 3 && watch.Elapsed < _timeout; id += 10)
            {
                await InsertAsync(healthy, id, 10);
            }

            long healthyCheckpoints = healthyFaults.HeaderWrites - checkpoints;
            bool stillHung = stalledFaults.StalledDataFlushes > 0;
            long stalledJournalDuringTheHang = stalled.DataStorage.JournalLength;

            stalledFaults.ReleaseDataFlushes();
            bool stalledCheckpointed = await Eventually(() => stalled.DataStorage.JournalLength < stalledJournal && worker.Fault is null);

            // Assert: the healthy database was checkpointed while the other's checkpoint hung, and
            // the hung checkpoint completed once its device answered.
            hung.ShouldBeTrue();
            healthyCheckpoints.ShouldBeGreaterThanOrEqualTo(3, $"healthy checkpoints while the other database's fsync hung for {watch.Elapsed}");
            stillHung.ShouldBeTrue();
            stalledJournalDuringTheHang.ShouldBe(stalledJournal);
            stalledCheckpointed.ShouldBeTrue();
            worker.Fault.ShouldBeNull();
            engine.State.ShouldBe(EngineState.Running);
            engine.OfflineDatabases.ShouldBeEmpty();
        }
        finally
        {
            stalledFaults.Clear();
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Workers: a page write-back that fails is retried after a backoff, and the pages reach the file once the fault clears")]
    public async Task PageWriteBackWorker_PageWritesFail_ShouldRetryAndRecoverWhileOtherDatabasesAreWritten()
    {
        // Arrange: the page writer runs every 50 ms; no checkpoint writes pages.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy, writeBack: TimeSpan.FromMilliseconds(50)));
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.PageWriteBack);
        var faults = strategy.Faults(failingDatabaseName);
        var healthyFaults = strategy.Faults(healthyDatabaseName);

        // Act: the failing database's page writes fail while it has dirty pages.
        faults.FailPageWrites = true;
        var during = Stopwatch.StartNew();
        await InsertAsync(failing, 100, 20);
        bool retried = await Eventually(() => worker.ConsecutiveFailures >= 2);
        var stateDuringTheFault = engine.State;
        var fault = worker.Fault;

        // The other database's pages are written back meanwhile.
        long healthyWrites = healthyFaults.PageWrites;
        await InsertAsync(healthy, 100, 20);
        bool healthyWritten = await Eventually(() => healthyFaults.PageWrites > healthyWrites);
        long failedPasses = worker.FailureCount;
        var elapsed = during.Elapsed;

        var atTheClear = strategy.Capture(failingDatabaseName).Data;
        faults.FailPageWrites = false;
        bool recovered = await Eventually(() =>
            engine.State == EngineState.Running && !strategy.Capture(failingDatabaseName).Data.AsSpan().SequenceEqual(atTheClear));

        // Assert
        retried.ShouldBeTrue();
        stateDuringTheFault.ShouldBe(EngineState.Faulted);
        Mentions(fault, "Injected page write failure").ShouldBeTrue(fault?.ToString());
        healthyWritten.ShouldBeTrue();
        ((double)failedPasses).ShouldBeLessThanOrEqualTo(elapsed / DatabaseEngineWorker.FailureBackoff + 2);
        recovered.ShouldBeTrue();
        worker.Fault.ShouldBeNull();
        engine.OfflineDatabases.ShouldBeEmpty();
        (await CountAsync(failing)).ShouldBe(20);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Persistent page write errors take only the failing database offline")]
    public async Task PageWriteBackWorker_PersistentStreamFailure_ShouldReportOnlyItsDatabaseOffline()
    {
        // Arrange
        using var guard = new CancellationTokenSource(_timeout);
        var clock = new ManualTimeProvider();
        var storage = new CrashCaptureSqlStorageStrategy();
        var options = new SqlDatabaseEngineOptions
        {
            StorageStrategy = storage,
            CheckpointInterval = TimeSpan.FromHours(1),
            CheckpointJournalSize = 0,
            PageWriteBackInterval = TimeSpan.FromMilliseconds(20),
            TimeProvider = clock,
            WorkerFailureMinimumPasses = 2
        };
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.PageWriteBack);
        string lane = worker.Name + " lane";
        var fault = new IOException();
        int failures = 0;
        // The lane can drain the journal before writing a page. Only the data
        // stream should fail, since a journal failure fences storage immediately.
        storage.ObserveDataWrites(failingDatabaseName, () =>
        {
            if (Thread.CurrentThread.Name != lane) { return; }
            Interlocked.Increment(ref failures);
            throw fault;
        });
        try
        {
            // Act
            await InsertAsync(failing, 0, 1);
            while (worker.Fault is null) { await Task.Delay(10, guard.Token); }
            var reported = worker.Fault;
            bool online = !failing.IsOffline;
            clock.Advance(options.WorkerFailureWindow);
            while (!failing.IsOffline) { await Task.Delay(10, guard.Token); }
            var refusal = await Should.ThrowAsync<DatabaseOfflineException>(async () => await failing.CreateSessionAsync(guard.Token));
            long writes = storage.PageWrites(healthyDatabaseName);
            await InsertAsync(healthy, 0, 1);
            while (storage.PageWrites(healthyDatabaseName) == writes || worker.Fault is not null)
            { await Task.Delay(10, guard.Token); }

            // Assert
            online.ShouldBeTrue();
            reported.ShouldBeSameAs(fault);
            failures.ShouldBeGreaterThanOrEqualTo(options.WorkerFailureMinimumPasses);
            var error = engine.GetOfflineError(failingDatabaseName).ShouldNotBeNull();
            error.Cause.ShouldBe(StorageOfflineCause.PageWriteBackFailures);
            error.GetBaseException().ShouldBeSameAs(fault);
            StorageOfflineException.Find(refusal).ShouldBeSameAs(error);
            engine.OfflineDatabases.ShouldBe([(DatabaseName)failingDatabaseName]);
            engine.State.ShouldBe(EngineState.Running);
            (await CountAsync(healthy)).ShouldBe(1);
        }
        finally
        {
            storage.ObserveDataWrites(failingDatabaseName, null);
        }
    }

    /// <summary>
    /// The flush worker's group flush fails in either of its two steps: the drain of the journal's
    /// append buffer (#1252) or the fsync after it (#1243). Either takes only its database offline
    /// with <see cref="StorageOfflineCause.JournalFlush"/>, on the worker's thread, while the worker
    /// records no failure of its own and keeps flushing the other database (#1268).
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Workers: a group-commit drain or fsync failure takes only its database offline, and the flush worker keeps serving the others")]
    [InlineData(DeviceFault.JournalFlush, 0)]
    [InlineData(DeviceFault.JournalWrite, 0)]
    [InlineData(DeviceFault.JournalFlush, 2100)]
    public async Task WriteAheadFlushWorker_JournalFails_ShouldTakeOnlyItsDatabaseOfflineAndKeepFlushing(DeviceFault fault, int completionPauseMilliseconds)
    {
        // Arrange: event 8 proves a worker flush; event 9 identifies committer self-help.
        // Construction keeps its short window, then commits get a generous hang guard.
        var window = TimeSpan.FromSeconds(2);
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.Durability = StorageCommitDurability.Grouped;
        options.GroupCommitWindow = window;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        failing.DataStorage.GroupCommitWindow = healthy.DataStorage.GroupCommitWindow = _timeout + TimeSpan.FromSeconds(5);
        using var commits = new EventSourceRecorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Storage"), EventLevel.Verbose);
        int EventsFor(string database, int id) => commits.Events.Count(item => item.EventId == id
            && item.Payload is { Count: > 0 } payload
            && SqlTestCatalog.MatchesLabel(payload[0], database));
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.WriteAheadFlush);
        var faults = strategy.Faults(failingDatabaseName);
        await using var session = await failing.CreateSessionAsync();

        // Act: the failing database's journal drain, or its fsync, fails under the worker's group
        // flush.
        faults.SwitchOn(fault);
        var error = await Record.ExceptionAsync(async () => await session.ExecuteAsync("INSERT INTO t (id, payload) VALUES (1, 'lost')"));
        // Exercise a caller continuation delayed by a busy runner after the worker has answered.
        await Task.Delay(completionPauseMilliseconds);
        var refusal = await Should.ThrowAsync<DatabaseOfflineException>(async () => await failing.CreateSessionAsync());

        // The worker keeps flushing the other database's grouped commits.
        await WriteGroupedInsertsAsync(healthy, 5);
        // The gate wakes committers before recording event 8; completed writes alone do not
        // prove that the recorder has observed every flush. The timeout is only a hang guard.
        (await Eventually(() => EventsFor(healthyDatabaseName, 8) >= 5)).ShouldBeTrue(
            "the recorder must observe all five worker flushes before their count is captured");

        int failingSelfHelp = EventsFor(failingDatabaseName, 9);
        int healthyFlushes = EventsFor(healthyDatabaseName, 8);
        int healthySelfHelp = EventsFor(healthyDatabaseName, 9);
        faults.Clear();
        var reopened = await engine.OpenDatabaseAsync(failingDatabaseName);

        // Assert: the worker's flush failed and released the commit, only its
        // database went offline, and the worker reported no failure of its own. A failed drain
        // ends the flush before its fsync.
        bool drain = fault == DeviceFault.JournalWrite;
        StorageOfflineException.Find(error.ShouldNotBeNull()).ShouldNotBeNull();
        failingSelfHelp.ShouldBe(0, "the failed flush must be worker-owned");
        (drain ? faults.JournalWriteFailures : faults.JournalFlushFailures).ShouldBeGreaterThanOrEqualTo(1);
        (drain ? faults.JournalWriteFailureThread : faults.JournalFlushFailureThread).ShouldBe(worker.Name + " lane");
        (drain ? faults.JournalFlushFailures : faults.JournalWriteFailures).ShouldBe(0);
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        refusal.Message.ShouldContain("a write or flush of the journal");
        StorageOfflineException.Find(refusal)!.Cause.ShouldBe(StorageOfflineCause.JournalFlush);
        StorageOfflineException.Find(refusal)!.Message.ShouldContain(drain ? "a write of the journal" : "a durable flush of the journal");
        healthyFlushes.ShouldBeGreaterThanOrEqualTo(5);
        healthySelfHelp.ShouldBe(0, "healthy grouped commits must be flushed by the worker");
        worker.Fault.ShouldBeNull();
        worker.FailureCount.ShouldBe(0);
        engine.State.ShouldBe(EngineState.Running);
        reopened.IsOffline.ShouldBeFalse();
        engine.OfflineDatabases.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Workers: a failed header slot write takes the database offline: later operations are refused and its files stop growing")]
    public async Task CheckpointWorker_HeaderWriteFails_ShouldTakeTheDatabaseOfflineUntilReopened()
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100)));
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        await InsertAsync(failing, 0, 10);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var faults = strategy.Faults(failingDatabaseName);
        await using var session = await failing.CreateSessionAsync();

        // Act: the next checkpoint's header slot write fails.
        faults.FailHeaderWrites = true;
        await session.ExecuteAsync("INSERT INTO t (id, payload) VALUES (10, 'before the fault')");
        bool offline = await Eventually(() => engine.OfflineDatabases.Contains((DatabaseName)failingDatabaseName));
        long journalAtTheFault = failing.DataStorage.JournalLength;
        var dataAtTheFault = strategy.Capture(failingDatabaseName);

        var refusals = new List<DatabaseOfflineException>
        {
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await failing.CreateSessionAsync()),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await session.ExecuteAsync("INSERT INTO t (id, payload) VALUES (11, 'refused')")),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await session.BeginTransactionAsync()),
        };

        // The checkpoint worker keeps visiting the engine: the healthy database is checkpointed.
        await InsertAsync(healthy, 0, 10);
        long healthyWritten = healthy.DataStorage.JournalLength;
        bool healthyCheckpointed = await Eventually(() => healthy.DataStorage.JournalLength < healthyWritten);
        var dataAfter = strategy.Capture(failingDatabaseName);

        faults.Clear();
        var reopened = await engine.OpenDatabaseAsync(failingDatabaseName);

        // Assert: offline with the coded refusal naming the header write, nothing written after
        // the failure, and no retry storm: the slot write was tried once.
        offline.ShouldBeTrue();
        refusals.ShouldAllBe(refusal => refusal.Diagnostics.Count == 1 && refusal.Diagnostics[0].Code == "CS04004" && refusal.Message.StartsWith("Database", StringComparison.Ordinal));
        refusals.ShouldAllBe(refusal => refusal.Message.Contains("a write of the file header", StringComparison.Ordinal));
        StorageOfflineException.Find(refusals[0])!.Cause.ShouldBe(StorageOfflineCause.HeaderWrite);
        faults.HeaderWriteFailures.ShouldBe(1);
        failing.DataStorage.JournalLength.ShouldBe(journalAtTheFault);
        dataAfter.Data.ShouldBe(dataAtTheFault.Data);
        dataAfter.Journal.ShouldBe(dataAtTheFault.Journal);
        healthyCheckpointed.ShouldBeTrue();
        worker.Fault.ShouldBeNull();
        worker.FailureCount.ShouldBe(0);
        engine.State.ShouldBe(EngineState.Running);
        reopened.IsOffline.ShouldBeFalse();
        (await CountAsync(reopened)).ShouldBe(11);
    }

    /// <summary>
    /// Two writers in flight when a failed header slot write, journal fsync or journal drain takes
    /// the database offline (#1268): the writer holding the row lock keeps it, because an
    /// offline database undoes nothing and releasing the lock without the undo would hand the next
    /// writer versions that were never undone, so the writer queued behind it must end with the
    /// coded refusal instead. It used to wait until the database was reopened. The
    /// drain of the journal's append buffer (#1252) goes offline through the same hook, so it ends
    /// the wait too, with <see cref="StorageOfflineCause.JournalFlush"/> as the cause.
    /// </summary>
    /// <remarks>
    /// Before the fault switches on, the test checks that the queued writer's transaction is open
    /// beside the holder's and its statement has not completed, on a database still online, as
    /// the blob engine's test checks; a fixed wait of 100 ms only assumed it. The check does not
    /// show that the writer reached the lock, since the lock manager cannot be asked about its
    /// waiters, and a writer still on its way there ends the same way: once the database is
    /// offline a lock wait is refused as it begins (<c>AbandonLockWaits</c>), with the same coded
    /// refusal.
    /// </remarks>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Workers: a writer queued for the writer lock when the database goes offline ends with the coded refusal")]
    [InlineData(DeviceFault.HeaderWrite)]
    [InlineData(DeviceFault.JournalFlush)]
    [InlineData(DeviceFault.JournalWrite)]
    public async Task QueuedWriter_DatabaseGoesOffline_ShouldEndWithTheOfflineRefusal(DeviceFault fault)
    {
        // Arrange: the checkpointer looks every 100 ms; one writer holds a row lock in
        // an explicit transaction, and another queues behind it.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100)));
        var failing = await CreateAsync(engine, failingDatabaseName);
        var faults = strategy.Faults(failingDatabaseName);
        await InsertAsync(failing, 0, 1);
        await using var holder = await failing.CreateSessionAsync();
        await using var queued = await failing.CreateSessionAsync();
        _ = await holder.BeginTransactionAsync();
        await holder.ExecuteAsync("UPDATE t SET payload = 'held' WHERE id = 0");
        var waiting = queued.ExecuteAsync("UPDATE t SET payload = 'queued' WHERE id = 0").AsTask();

        // The queued writer's transaction is open beside the holder's, and its statement has not
        // completed, on a database still online.
        await Eventually(() => waiting.IsCompleted || failing.Coordinator.GetOpenContexts().Count == 2);
        bool queuedWhileOnline = !waiting.IsCompleted && failing.Coordinator.GetOpenContexts().Count == 2 && !failing.IsOffline;
        string queuedState = $"queued {waiting.Status}, {failing.Coordinator.GetOpenContexts().Count} open contexts, offline {failing.IsOffline}";

        // Act: the next checkpoint's header slot write, its journal fsync, or the drain of the
        // journal's append buffer that leads it, fails.
        faults.SwitchOn(fault);

        // The holder writes again, so the next checkpoint is due (it may already be refused).
        await Record.ExceptionAsync(async () => await holder.ExecuteAsync("INSERT INTO t (id, payload) VALUES (2, 'held-2')"));
        bool offline = await Eventually(() => engine.OfflineDatabases.Contains((DatabaseName)failingDatabaseName));
        bool ended = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(5))) == waiting;
        var queuedRefusal = ended ? await Record.ExceptionAsync(() => waiting) : null;
        var holderRefusal = await Record.ExceptionAsync(async () => await holder.ExecuteAsync("INSERT INTO t (id, payload) VALUES (3, 'after')"));

        faults.Clear();
        var reopened = await engine.OpenDatabaseAsync(failingDatabaseName);

        // Assert: both writers got the coded refusal naming what failed, and the reopen kept
        // neither write.
        queuedWhileOnline.ShouldBeTrue(queuedState);
        offline.ShouldBeTrue();
        ended.ShouldBeTrue("the queued writer was still waiting five seconds after the database went offline");
        queuedRefusal.ShouldBeOfType<DatabaseOfflineException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        StorageOfflineException.Find(queuedRefusal)!.Cause.ShouldBe(fault == DeviceFault.HeaderWrite ? StorageOfflineCause.HeaderWrite : StorageOfflineCause.JournalFlush);
        holderRefusal.ShouldBeOfType<DatabaseOfflineException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        reopened.IsOffline.ShouldBeFalse();
        (await CountAsync(reopened)).ShouldBe(1);
    }

    // Since the engine derives from DatabaseEngine (concrete-types plan, phase 4), a registered
    // worker is a DatabaseEngineWorker, whose loop lets nothing escape: the pass that throws is
    // recorded and the next one runs after the backoff. The interface-only worker this test drove
    // until then cannot be registered any more.
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Workers: a registered worker whose pass throws is run again, and the engine reports Faulted")]
    public async Task Pump_RegisteredWorkerPassThrows_ShouldRunItAgainAndReportFaulted()
    {
        // Arrange
        var worker = new EscapingWorker();
        var builder = SqlDatabaseEngine.CreateBuilder("escaping-worker");
        builder.AddWorker(_ => worker);
        await using var engine = builder.Build();

        // Act
        bool restarted = await Eventually(() => worker.Runs >= 2);
        var state = engine.State;
        await engine.DisposeAsync();

        // Assert
        restarted.ShouldBeTrue();
        state.ShouldBe(EngineState.Faulted);
        worker.Stopped.ShouldBeTrue();
    }

    /// <summary>
    /// The checkpointer skips a database its holder closed, rather than only tolerating its
    /// disposed storage (the closed-database fix, concrete-types plan §6.4 "Sql at P4"). A close
    /// that is not idle leaves the journal untruncated: here another storage bracket holds
    /// every data page through the close, so the rolled-back transaction's deferred undo still
    /// fails when the close retries it, and the close keeps its writer in flight (#1226). The
    /// closed data set then stays due for a checkpoint that can never run, and the storage refuses
    /// it with <see cref="StorageTransactionException"/>, not <see cref="ObjectDisposedException"/>,
    /// so <c>SqlDatabaseEngine.IsOpen</c> does not cover it. Without the skip, the failure the
    /// checkpointer had recorded for the database never ended and the engine reported
    /// <see cref="EngineState.Faulted"/> for good; <c>SqlCheckpointWorker.IsCheckpointDue</c> is
    /// false for a closed database, so the first pass after the failure's backoff ends the record.
    /// The KeyValuePair, Graph and Documents suites carry the same test.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Workers: a failing database closed with a writer in flight ends its checkpoint failure, and the engine runs again")]
    public async Task CheckpointWorker_FailingDatabaseClosedWithAWriterInFlight_ShouldEndItsFailureAndLeaveTheEngineRunning()
    {
        // Arrange: the checkpointer looks every 100 ms and records a failure for a database whose
        // page writes fail.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100)));
        var failing = await CreateAsync(engine, failingDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var faults = strategy.Faults(failingDatabaseName);
        faults.FailPageWrites = true;
        await InsertAsync(failing, 0, 20);
        bool failed = await Eventually(() => worker.ConsecutiveFailures >= 1);

        // A rolled-back transaction whose undo is deferred: another bracket holds every data page
        // through the close, so no checkpoint of the data set can run from here on either.
        await using (var session = await failing.CreateSessionAsync())
        {
            var transaction = await session.BeginTransactionAsync();
            await session.ExecuteAsync("INSERT INTO t (id, payload) VALUES (1000, 'rolled back')");
            faults.FailPageWrites = false;
            _ = PageWriteLockHolder.LockEveryPage(failing.DataStorage); // abandoned with the storage
            await transaction.RollbackAsync();
        }

        // Act: the close retries the undo, which fails the same way, and keeps the writer in flight.
        await Should.ThrowAsync<StorageTransactionException>(async () => await failing.DisposeAsync());
        bool recovered = await Eventually(() => engine.State == EngineState.Running && worker.Fault is null);

        // Assert
        failed.ShouldBeTrue();
        recovered.ShouldBeTrue($"{engine.State}: {worker.Name} {worker.ConsecutiveFailures} consecutive failed passes, {worker.Fault}");
        worker.ConsecutiveFailures.ShouldBe(0);
        engine.OfflineDatabases.ShouldBeEmpty();
    }

    /// <summary>
    /// A checkpoint failure that persists takes the database offline (owner decisions 25 of
    /// 2026-10-06 and 42 of 2026-10-07): once the checkpoint worker's failures of it have lasted the
    /// engine's window across its minimum of failed passes, the engine takes it offline with
    /// <see cref="StorageOfflineCause.CheckpointFailures"/>, and only it: the other database stays
    /// online and keeps being checkpointed. The window is measured on the engine's clock, which the
    /// test moves: the minimum of failed passes, each a backoff after the one before it, leaves the
    /// database online while the window has not passed, and the first failed pass past it takes the
    /// database offline. Every operation is then refused with CS04004, and once the fault clears the
    /// reopen brings the database back with its rows. Before decision 25 the worker retried it
    /// every second for as long as the process ran, and its journal grew without bound.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: a checkpoint failure that persists past the window across the minimum of passes takes only its database offline")]
    public async Task CheckpointWorker_FailurePersistsPastTheWindow_ShouldTakeOnlyItsDatabaseOffline()
    {
        // Arrange: the checkpointer looks every 100 ms; the default window of 100 s and minimum of
        // three failed passes, on a clock the test moves.
        var clock = new ManualTimeProvider();
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100));
        options.WorkerFailureWindow = DatabaseEngine.DefaultWorkerFailureWindow;
        options.WorkerFailureMinimumPasses = DatabaseEngine.DefaultWorkerFailureMinimumPasses;
        options.TimeProvider = clock;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var faults = strategy.Faults(failingDatabaseName);

        // Act: every data page write of one database fails while its journal is due, for good. The
        // minimum of failed passes, a backoff apart, passes inside the window.
        faults.FailPageWrites = true;
        await InsertAsync(failing, 0, 20);
        bool failedTheMinimum = await Eventually(() => worker.FailureCount >= DatabaseEngine.DefaultWorkerFailureMinimumPasses);
        bool onlineInsideTheWindow = !failing.IsOffline && engine.OfflineDatabases.Count == 0;
        long passesInsideTheWindow = worker.FailureCount;

        // The window passes on the engine's clock; the next failed pass gives up on the database.
        clock.Advance(DatabaseEngine.DefaultWorkerFailureWindow);
        bool offline = await Eventually(() => engine.OfflineDatabases.Contains((DatabaseName)failingDatabaseName));
        var refusal = await Should.ThrowAsync<DatabaseOfflineException>(async () => await failing.CreateSessionAsync());
        var error = engine.GetOfflineError(failingDatabaseName);

        // The checkpointer keeps serving the other database, and the failure record ends.
        await InsertAsync(healthy, 0, 20);
        long healthyWritten = healthy.DataStorage.JournalLength;
        bool healthyCheckpointed = await Eventually(() => healthy.DataStorage.JournalLength < healthyWritten);
        bool running = await Eventually(() => worker.Fault is null && engine.State == EngineState.Running);
        long failedPasses = worker.FailureCount;
        var offlineList = engine.OfflineDatabases.ToArray();

        faults.Clear();
        var reopened = await engine.OpenDatabaseAsync(failingDatabaseName);

        // Assert: online through the minimum of passes inside the window, offline on a failed pass
        // past it.
        failedTheMinimum.ShouldBeTrue();
        onlineInsideTheWindow.ShouldBeTrue();
        offline.ShouldBeTrue();
        failedPasses.ShouldBeGreaterThan(passesInsideTheWindow);
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        refusal.Diagnostics.ShouldContain(d => d.Code == "CS04004");
        refusal.Message.ShouldStartWith("Database", Case.Sensitive);
        refusal.Message.ShouldContain("its checkpoints kept failing");
        var cause = StorageOfflineException.Find(refusal).ShouldNotBeNull();
        cause.Cause.ShouldBe(StorageOfflineCause.CheckpointFailures);
        cause.Message.ShouldContain($"'{worker.Name}'");
        cause.Message.ShouldContain("passes in a row over 100 s, at least the engine's window of 100 s", Case.Sensitive);
        Mentions(refusal, "Injected page write failure").ShouldBeTrue(refusal.ToString());
        error.ShouldNotBeNull().Cause.ShouldBe(StorageOfflineCause.CheckpointFailures);
        offlineList.ShouldBe([(DatabaseName)failingDatabaseName]);
        healthy.IsOffline.ShouldBeFalse();
        healthyCheckpointed.ShouldBeTrue();
        running.ShouldBeTrue();
        reopened.IsOffline.ShouldBeFalse();
        engine.OfflineDatabases.ShouldBeEmpty();
        (await CountAsync(reopened)).ShouldBe(20);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - An admitted bracket crosses the cap and repeated checkpoint failure takes only its database offline (#1283)")]
    public async Task CheckpointWorker_JournalPastTheCap_ShouldTakeOnlyItsDatabaseOffline()
    {
        // Arrange: a live failure window and a cap of four times the checkpoint size.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.CheckpointJournalSize = paceJournalSize;
        options.WorkerFailureMinimumPasses = DatabaseEngine.DefaultWorkerFailureMinimumPasses;
        options.PageWriteBackInterval = TimeSpan.FromMilliseconds(20);
        options.JournalSizeLimit = 4 * paceJournalSize;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = (SqlCheckpointWorker)WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var passes = new ConcurrentQueue<DatabaseWorkerPass>();
        worker.PassCompleted = passes.Enqueue;
        var faults = strategy.Faults(failingDatabaseName);

        // Act: the failing database's journal grows past the cap while its checkpoints fail.
        faults.FailPageWrites = true;
        try
        {
            using (Assimalign.Cohesion.Database.Transactions.TransactionCheckpointInterlock.ForStorage(failing.DataStorage).Enter("CapCrossing"))
            {
                using var bracket = failing.DataStorage.BeginTransaction("CapCrossing");
                for (int pageIndex = 0; pageIndex <= options.JournalSizeLimit / 8192; pageIndex++)
                { using var page = failing.DataStorage.AllocatePageForWrite(bracket, PageType.Data); page.Page.AsBodySpan().Fill(1); }
                bracket.Commit();
            }
        }
        catch (DatabaseOfflineException)
        {
            // A failed checkpoint found the journal past the cap between two writes.
        }

        bool offline = await Eventually(() => engine.OfflineDatabases.Contains((DatabaseName)failingDatabaseName));
        long failedPasses = worker.FailureCount;
        bool failedTwice = await Eventually(() => worker.FailureCount >= 2);
        var refusal = await Should.ThrowAsync<DatabaseOfflineException>(async () => await failing.CreateSessionAsync());

        // The other database is still checkpointed by size.
        long checkpoints = strategy.Faults(healthyDatabaseName).HeaderWrites;
        for (int id = 0; strategy.Faults(healthyDatabaseName).HeaderWrites == checkpoints && id < 100_000; id += 10)
        {
            await InsertAsync(healthy, id, 10);
        }

        // The offline state can become visible before its completed pass is published.
        bool offlineVisitObserved = await Eventually(() => passes.SelectMany(pass => pass.Visits)
            .Any(visit => visit.Database == failingDatabaseName && visit.Offline));

        // Assert
        offlineVisitObserved.ShouldBeTrue();
        passes.SelectMany(pass => pass.Visits).ShouldContain(visit => visit.Database == failingDatabaseName && visit.GiveUpRequested);
        passes.SelectMany(pass => pass.Visits).ShouldContain(visit => visit.Database == failingDatabaseName && visit.Offline);
        worker.PassCompleted = null;
        offline.ShouldBeTrue();
        // Long before the window: fewer failed passes than the window holds at the backoff.
        failedPasses.ShouldBeLessThan((long)(DatabaseEngine.DefaultWorkerFailureWindow / DatabaseEngineWorker.FailureBackoff));
        failedTwice.ShouldBeTrue();
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        refusal.Message.ShouldContain("its journal grew past its engine's limit while its checkpoints kept failing");
        var cause = StorageOfflineException.Find(refusal).ShouldNotBeNull();
        cause.Cause.ShouldBe(StorageOfflineCause.JournalSizeLimit);
        cause.Message.ShouldContain($"past the engine's limit of {options.JournalSizeLimit} bytes");
        cause.Message.ShouldContain($"'{worker.Name}'");
        cause.Message.ShouldContain("passes in a row");
        engine.OfflineDatabases.ShouldBe([(DatabaseName)failingDatabaseName]);
        healthy.IsOffline.ShouldBeFalse();
        strategy.Faults(healthyDatabaseName).HeaderWrites.ShouldBeGreaterThan(checkpoints);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A pending checkpoint stays online beyond the worker window (#1283)")]
    public async Task CheckpointWorker_JournalPending_ShouldStayOnlineBeyondTheFailureWindow()
    {
        // Arrange: a long physical holder, with no failing operation.
        using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var options = Options(new FaultInjectingJournalSqlStorageStrategy(durable: true));
        options.WorkerFailureMinimumPasses = DatabaseEngine.DefaultWorkerFailureMinimumPasses;
        options.PageWriteBackInterval = TimeSpan.FromMilliseconds(20);
        var clock = new ManualTimeProvider(); options.TimeProvider = clock;
        await using var engine = SqlDatabaseEngine.Create("pending-window", options);
        var database = await engine.CreateDatabaseAsync("pending", ceiling.Token);
        var worker = (SqlCheckpointWorker)WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        long attempts = 0;
        worker.BeforeCheckpoint = _ => Interlocked.Increment(ref attempts);
        var gate = Assimalign.Cohesion.Database.Transactions.TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        using var outside = database.DataStorage.BeginTransaction("LongHolder");
        gate.JournalSizeLimit = 2;
        // The engine's own checkpoint worker may hold the gate for a moment, so this one waits for its turn.
        Should.Throw<StorageTransactionException>(() => database.Coordinator.TryCheckpoint(TimeSpan.FromSeconds(30), ceiling.Token));
        gate.ObserveAdmissionPause().ShouldBeTrue();
        var writer = Task.Factory.StartNew(() => { using var admission = gate.Enter("ParkedWriter", cancellationToken: ceiling.Token); },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            while (Volatile.Read(ref attempts) < 3) { engine.CheckpointNeededSignal.Set(); await Task.Delay(1, ceiling.Token); }
            long before = Volatile.Read(ref attempts);
            // Act: time alone cannot turn a pending checkpoint into a failure.
            clock.Advance(2 * DatabaseEngine.DefaultWorkerFailureWindow);
            while (Volatile.Read(ref attempts) < before + 3) { engine.CheckpointNeededSignal.Set(); await Task.Delay(1, ceiling.Token); }
            // Assert
            database.IsOffline.ShouldBeFalse(); worker.FailureCount.ShouldBe(0);
            writer.IsCompleted.ShouldBeFalse(); gate.IsAdmissionPaused.ShouldBeTrue();
            outside.Rollback(); database.Coordinator.Checkpoint(ceiling.Token);
            await writer.WaitAsync(ceiling.Token);
        }
        finally
        {
            worker.BeforeCheckpoint = null;
            gate.JournalSizeLimit = 0;
            if (outside.IsActive) { outside.Rollback(); }
            await writer.WaitAsync(ceiling.Token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Paused failures recover inside the window or wake every writer offline (#1283)")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CheckpointWorker_JournalAdmissionPaused_ShouldApplyTheFailureWindow(bool recover, bool checkpointOnly)
    {
        // Arrange: a reachable failure window and a live page write-back worker.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.CheckpointJournalSize = paceJournalSize;
        options.JournalSizeLimit = 4 * paceJournalSize;
        options.WorkerFailureMinimumPasses = DatabaseEngine.DefaultWorkerFailureMinimumPasses;
        options.PageWriteBackInterval = TimeSpan.FromMilliseconds(20);
        var clock = new ManualTimeProvider(); options.TimeProvider = clock;
        await using var engine = SqlDatabaseEngine.Create("pause-window", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var writeBack = WorkerOf(engine, DatabaseEngineWorkerKind.PageWriteBack);
        var faults = strategy.Faults(failingDatabaseName);
        var gate = Assimalign.Cohesion.Database.Transactions.TransactionCheckpointInterlock.ForStorage(failing.DataStorage);
        faults.FailPageWrites = !checkpointOnly;
        if (checkpointOnly) { CheckpointLoad.SetBeforeCheckpoint(failing.Coordinator, _ => throw new IOException("checkpoint-only failure")); }
        // One admitted bracket reaches the threshold, leaving real dirty pages.
        using (gate.Enter("Seed", cancellationToken: guard.Token))
        {
            using var bracket = failing.DataStorage.BeginTransaction("Seed");
            for (int pageIndex = 0; pageIndex <= options.JournalSizeLimit / (2 * 8192); pageIndex++)
            {
                using var page = failing.DataStorage.AllocatePageForWrite(bracket, PageType.Data); page.Page.AsBodySpan().Fill(1);
                guard.Token.ThrowIfCancellationRequested();
            }
            bracket.Commit();
        }
        gate.ObserveAdmissionPause().ShouldBeTrue();
        var journal = failing.DataStorage.WriteAheadJournal;
        long held = journal.Length;
        long heldLsn = journal.LastLsn;
        var source = EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Transactions");
        using var admissionEvents = new EventSourceRecorder(source, EventLevel.Verbose);
        var parked = Enumerable.Range(0, 4).Select(index => Task.Factory.StartNew(() =>
        { using var admission = gate.Enter("ParkedWriter", owner: index + 1, cancellationToken: guard.Token); },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            // Act: every writer has parked before the ordinary failure window expires.
            while (admissionEvents.Events.Where(e => e.EventId == 25 && Equals(e.Payload![0], failing.DataStorage.Name.ToString()))
                .Select(e => (long)e.Payload![2]!).Distinct().Count() < 4)
            { await Task.Delay(1, guard.Token); }
            // Both workers reach the ordinary minimum inside the window.
            while (worker.FailureCount < DatabaseEngine.DefaultWorkerFailureMinimumPasses ||
                (!checkpointOnly && writeBack.FailureCount < DatabaseEngine.DefaultWorkerFailureMinimumPasses))
            { await Task.Delay(10, guard.Token); }
            failing.IsOffline.ShouldBeFalse();
            bool heldFailure = engine.HasFailingWorker(failingDatabaseName);
            held.ShouldBeLessThan(options.JournalSizeLimit);
            CheckpointLoad.AssertOnlyCheckpointRetries(journal, held, heldLsn);
            parked.ShouldAllBe(task => !task.IsCompleted);
            if (recover)
            {
                heldFailure.ShouldBeTrue();
                CheckpointLoad.SetBeforeCheckpoint(failing.Coordinator, null);
                faults.Clear();
                await Task.WhenAll(parked).WaitAsync(guard.Token);
                while (engine.HasFailingWorker(failingDatabaseName)) { await Task.Delay(10, guard.Token); }
                failing.IsOffline.ShouldBeFalse(); gate.IsAdmissionPaused.ShouldBeFalse();
            }
            else
            {
                clock.Advance(DatabaseEngine.DefaultWorkerFailureWindow);
                while (!failing.IsOffline) { await Task.Delay(10, guard.Token); }
                heldFailure.ShouldBeTrue();
                // Assert: the same fence reaches every parked writer, then reopen recovers.
                var offline = failing.DataStorage.OfflineError.ShouldNotBeNull();
                if (checkpointOnly) { offline.Cause.ShouldBe(StorageOfflineCause.CheckpointFailures); }
                offline.Cause.ShouldBeOneOf(StorageOfflineCause.CheckpointFailures, StorageOfflineCause.PageWriteBackFailures);
                foreach (var task in parked)
                { (await Should.ThrowAsync<StorageOfflineException>(() => task.WaitAsync(guard.Token))).ShouldBeSameAs(offline); }
                CheckpointLoad.SetBeforeCheckpoint(failing.Coordinator, null);
                faults.Clear();
                var reopened = await engine.OpenDatabaseAsync(failingDatabaseName, guard.Token);
                reopened.IsOffline.ShouldBeFalse();
            }
            healthy.IsOffline.ShouldBeFalse();
        }
        finally
        {
            CheckpointLoad.SetBeforeCheckpoint(failing.Coordinator, null);
            faults.Clear(); gate.JournalSizeLimit = 0;
            try { await Task.WhenAll(parked).WaitAsync(guard.Token); }
            catch (StorageOfflineException) { }
        }
    }

    /// <summary>
    /// A journal that reached the engine's cap with no failure at all (a starved checkpointer,
    /// #1283) is not taken offline by one transient checkpoint failure (owner decision 25):
    /// the cap needs a second failed checkpoint in a row. One admitted bracket can cross the cap;
    /// J/2 still requests its checkpoint with the size trigger off. One page write fails and
    /// the retry truncates the journal after that transient failure.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: one transient checkpoint failure of a journal already past the cap leaves the database online")]
    public async Task CheckpointWorker_JournalPastTheCapOneTransientFailure_ShouldLeaveTheDatabaseOnline()
    {
        // Arrange: one admitted bracket crosses the cap with the size trigger disabled.
        // Admission itself requests a checkpoint; later brackets cannot keep growing the journal.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.CheckpointJournalSize = 0;
        options.JournalSizeLimit = 4 * paceJournalSize;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var database = await CreateAsync(engine, failingDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var faults = strategy.Faults(failingDatabaseName);
        long grown;
        using (Assimalign.Cohesion.Database.Transactions.TransactionCheckpointInterlock.ForStorage(database.DataStorage).Enter("CapCrossing"))
        {
            using var bracket = database.DataStorage.BeginTransaction("CapCrossing");
            for (int pageIndex = 0; pageIndex <= options.JournalSizeLimit / 8192; pageIndex++)
            { using var page = database.DataStorage.AllocatePageForWrite(bracket, PageType.Data); page.Page.AsBodySpan().Fill(1); }
            faults.FailNextPageWrites(1);
            bracket.Commit();
            grown = database.DataStorage.JournalLength;
        }


        // Act: the size trigger is armed and exactly one page write fails, so the first checkpoint
        // fails and the worker's retry, a backoff later, finds the fault gone. A fault the test
        // switched off after seeing the failure raced that retry: under load the retry ran first,
        // failed too, and two failed checkpoints of a journal past the cap took the database offline.
        database.DataStorage.CheckpointJournalSize = paceJournalSize;
        bool failed = await Eventually(() => worker.FailureCount >= 1);
        bool truncated = await Eventually(() => worker.Fault is null && database.DataStorage.JournalLength < grown);

        // Assert
        grown.ShouldBeGreaterThanOrEqualTo(options.JournalSizeLimit);
        grown.ShouldBeLessThanOrEqualTo(options.JournalSizeLimit + 2 * 8192);
        failed.ShouldBeTrue();
        truncated.ShouldBeTrue();
        faults.PageWriteFailures.ShouldBe(1);
        worker.FailureCount.ShouldBe(1);
        database.IsOffline.ShouldBeFalse();
        engine.OfflineDatabases.ShouldBeEmpty();
        engine.GetOfflineError(failingDatabaseName).ShouldBeNull();
        engine.State.ShouldBe(EngineState.Running);
    }

    /// <summary>
    /// A transient checkpoint failure leaves the database online (owner decisions 25 and 42): a
    /// streak of the minimum of failed passes ends when the fault clears and a checkpoint finishes,
    /// 60 s into the window on the engine's clock; a second streak starts the window again, so the
    /// database is never taken offline although its two streaks span 120 s of the clock.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: a transient checkpoint failure under the window leaves the database online, and the window starts again")]
    public async Task CheckpointWorker_TransientFailureUnderTheWindow_ShouldLeaveTheDatabaseOnline()
    {
        // Arrange: the checkpointer looks every 100 ms; the default window of 100 s and minimum of
        // three failed passes, on a clock the test moves.
        var clock = new ManualTimeProvider();
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy, checkpoint: TimeSpan.FromMilliseconds(100));
        options.WorkerFailureWindow = DatabaseEngine.DefaultWorkerFailureWindow;
        options.WorkerFailureMinimumPasses = DatabaseEngine.DefaultWorkerFailureMinimumPasses;
        options.TimeProvider = clock;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var worker = WorkerOf(engine, DatabaseEngineWorkerKind.Checkpoint);
        var faults = strategy.Faults(failingDatabaseName);

        // Act: two transient faults, each failing the minimum of passes over 60 s of the clock.
        var rounds = new List<(bool Failed, bool Recovered)>();
        for (int round = 0; round < 2; round++)
        {
            faults.FailPageWrites = true;
            long before = worker.FailureCount;
            await InsertAsync(failing, round * 100, 20);
            bool failed = await Eventually(() => worker.FailureCount > before);
            clock.Advance(TimeSpan.FromSeconds(60));
            failed &= await Eventually(() => worker.ConsecutiveFailures >= DatabaseEngine.DefaultWorkerFailureMinimumPasses);
            faults.FailPageWrites = false;
            long journal = failing.DataStorage.JournalLength;
            bool recovered = await Eventually(() => worker.Fault is null && failing.DataStorage.JournalLength < journal);
            rounds.Add((failed, recovered));
        }

        // Assert
        rounds.ShouldAllBe(round => round.Failed && round.Recovered);
        worker.FailureCount.ShouldBeGreaterThanOrEqualTo(2 * DatabaseEngine.DefaultWorkerFailureMinimumPasses);
        clock.Elapsed.ShouldBe(TimeSpan.FromSeconds(120));
        failing.IsOffline.ShouldBeFalse();
        engine.OfflineDatabases.ShouldBeEmpty();
        engine.GetOfflineError(failingDatabaseName).ShouldBeNull();
        engine.State.ShouldBe(EngineState.Running);
        (await CountAsync(failing)).ShouldBe(40);
    }

    /// <summary>
    /// A full version-purge pass that fails on one database is run again for that database alone a
    /// backoff after the failure, not at the next maintenance interval (owner decision 46), and the
    /// database's failure ends with the first retry that completes once the fault clears. The full
    /// pass and its retries are scheduled on the engine's clock, which the test moves, and the test
    /// runs the passes; the maintenance interval is an hour, so only the retry runs the full pass
    /// again. Before the decision a pass between full passes only retried deferred undo, so a failing
    /// full pass held its database's failure, and Blob's refusal of it, for a whole interval.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: a failed full version-purge pass is retried for its database alone after the backoff, and its failure ends once a retry completes")]
    public async Task VersionPurgeWorker_FullPassFails_ShouldRetryItAfterTheBackoffAndRecover()
    {
        // Arrange: a full pass due once an hour on a clock the test moves; a hook fails one
        // database's full pass until the test clears it.
        var clock = new ManualTimeProvider();
        var options = Options(new FaultInjectingJournalSqlStorageStrategy());
        options.TimeProvider = clock;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        await CreateAsync(engine, failingDatabaseName);
        await CreateAsync(engine, healthyDatabaseName);
        var worker = (SqlVersionPurgeWorker)WorkerOf(engine, DatabaseEngineWorkerKind.VersionPurge);
        var fullPasses = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        bool fail = true;
        worker.BeforeFullPass = database =>
        {
            fullPasses.AddOrUpdate(database.Name, 1, static (_, count) => count + 1);
            if (Volatile.Read(ref fail) && database.Name == failingDatabaseName)
            {
                throw new InvalidOperationException("Injected version purge failure");
            }
        };

        // Act: the first full pass fails on one database.
        clock.Advance(options.MaintenanceInterval);
        CheckpointPace.RunSettled(worker, CancellationToken.None);
        var afterTheFailure = (Failing: fullPasses.GetValueOrDefault(failingDatabaseName), Healthy: fullPasses.GetValueOrDefault(healthyDatabaseName), Refused: engine.HasFailingWorker(failingDatabaseName));

        // A pass before the backoff has passed does not run it again, and keeps the failure.
        CheckpointPace.RunSettled(worker, CancellationToken.None);
        var beforeTheBackoff = (Failing: fullPasses.GetValueOrDefault(failingDatabaseName), Refused: engine.HasFailingWorker(failingDatabaseName));

        // The backoff passes: the full pass runs again for the failing database alone, and fails.
        clock.Advance(DatabaseEngineWorker.FailureBackoff);
        CheckpointPace.RunSettled(worker, CancellationToken.None);
        var afterTheRetry = (Failing: fullPasses.GetValueOrDefault(failingDatabaseName), Healthy: fullPasses.GetValueOrDefault(healthyDatabaseName), Failures: worker.ConsecutiveFailures);

        // The fault clears; the next retry, a backoff later, completes.
        Volatile.Write(ref fail, false);
        clock.Advance(DatabaseEngineWorker.FailureBackoff);
        CheckpointPace.RunSettled(worker, CancellationToken.None);

        // Assert
        afterTheFailure.ShouldBe((1, 1, true));
        beforeTheBackoff.ShouldBe((1, true));
        afterTheRetry.ShouldBe((2, 1, 2));
        fullPasses.GetValueOrDefault(failingDatabaseName).ShouldBe(3);
        fullPasses.GetValueOrDefault(healthyDatabaseName).ShouldBe(1);
        worker.Fault.ShouldBeNull();
        worker.ConsecutiveFailures.ShouldBe(0);
        engine.HasFailingWorker(failingDatabaseName).ShouldBeFalse();
        engine.State.ShouldBe(EngineState.Running);
        engine.OfflineDatabases.ShouldBeEmpty();
    }

    /// <summary>
    /// A full version-purge pass that keeps failing takes only its database offline at about the
    /// engine's worker failure window (owner decisions 42 and 46): retried a backoff after each
    /// failure, its third failed pass in a row comes 101 s after its first on the engine's clock,
    /// which the test moves, past the default window of 100 s. Retried only at the next maintenance
    /// interval, an hour here, it took two more intervals.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: a full version-purge pass that keeps failing takes only its database offline at about the window, not intervals later")]
    public async Task VersionPurgeWorker_FullPassKeepsFailing_ShouldTakeOnlyItsDatabaseOfflineAtAboutTheWindow()
    {
        // Arrange: the default window of 100 s and minimum of three failed passes, and a full pass
        // due once an hour, on a clock the test moves; a hook fails one database's full pass.
        var clock = new ManualTimeProvider();
        var options = Options(new FaultInjectingJournalSqlStorageStrategy());
        options.WorkerFailureWindow = DatabaseEngine.DefaultWorkerFailureWindow;
        options.WorkerFailureMinimumPasses = DatabaseEngine.DefaultWorkerFailureMinimumPasses;
        options.TimeProvider = clock;
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var worker = (SqlVersionPurgeWorker)WorkerOf(engine, DatabaseEngineWorkerKind.VersionPurge);
        worker.BeforeFullPass = database =>
        {
            if (database.Name == failingDatabaseName)
            {
                throw new InvalidOperationException("Injected version purge failure");
            }
        };

        // Act: the full pass fails, its retry a backoff later fails, and the retry once the window
        // has passed is the third failed pass in a row.
        clock.Advance(options.MaintenanceInterval);
        worker.RunIteration(CancellationToken.None);
        clock.Advance(DatabaseEngineWorker.FailureBackoff);
        worker.RunIteration(CancellationToken.None);
        bool onlineInsideTheWindow = !failing.IsOffline && engine.OfflineDatabases.Count == 0;
        clock.Advance(DatabaseEngine.DefaultWorkerFailureWindow);
        worker.RunIteration(CancellationToken.None);
        bool offline = await Eventually(() => engine.OfflineDatabases.Contains((DatabaseName)failingDatabaseName));
        var refusal = await Should.ThrowAsync<DatabaseOfflineException>(async () => await failing.CreateSessionAsync());

        // Assert
        onlineInsideTheWindow.ShouldBeTrue();
        offline.ShouldBeTrue();
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        refusal.Message.ShouldContain("its version purge kept failing");
        var cause = StorageOfflineException.Find(refusal).ShouldNotBeNull();
        cause.Cause.ShouldBe(StorageOfflineCause.VersionPurgeFailures);
        cause.Message.ShouldContain($"'{worker.Name}'");
        cause.Message.ShouldContain("on 3 passes in a row over 101 s, at least the engine's window of 100 s", Case.Sensitive);
        Mentions(refusal, "Injected version purge failure").ShouldBeTrue(refusal.ToString());
        engine.OfflineDatabases.ShouldBe([(DatabaseName)failingDatabaseName]);
        healthy.IsOffline.ShouldBeFalse();
        (await CountAsync(healthy)).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Workers: the worker failure window, its minimum of passes and the journal cap have their defaults, are validated, and reach the engine through the builder")]
    public async Task Options_WorkerLimits_ShouldDefaultValidateAndReachTheEngine()
    {
        // Arrange
        var defaults = new SqlDatabaseEngineOptions();
        var builder = SqlDatabaseEngine.CreateBuilder("worker-limits");
        builder.Options.WorkerFailureWindow = TimeSpan.FromSeconds(30);
        builder.Options.WorkerFailureMinimumPasses = 4;
        builder.Options.JournalSizeLimit = 512L * 1024 * 1024;

        // Act
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new());
        await using var timeOnly = SqlDatabaseEngine.Create("sql-engine", new() { CheckpointJournalSize = 0 });
        await using var built = builder.Build();

        // Assert: a hundred seconds across at least three failed passes (owner decision 42), and
        // four times the checkpoint size (1 GiB at its default, or with the size trigger off); a
        // window that is not positive or past the maximum, a minimum below one pass, and a journal
        // limit set below the checkpoint size are refused.
        defaults.WorkerFailureWindow.ShouldBe(DatabaseEngine.DefaultWorkerFailureWindow);
        defaults.WorkerFailureMinimumPasses.ShouldBe(DatabaseEngine.DefaultWorkerFailureMinimumPasses);
        defaults.JournalSizeLimit.ShouldBe(0);
        engine.WorkerFailureWindow.ShouldBe(TimeSpan.FromSeconds(100));
        engine.WorkerFailureMinimumPasses.ShouldBe(3);
        engine.JournalSizeLimit.ShouldBe(4 * defaults.CheckpointJournalSize);
        timeOnly.JournalSizeLimit.ShouldBe(1024L * 1024 * 1024);
        built.WorkerFailureWindow.ShouldBe(TimeSpan.FromSeconds(30));
        built.WorkerFailureMinimumPasses.ShouldBe(4);
        built.JournalSizeLimit.ShouldBe(512L * 1024 * 1024);
        Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("sql-engine", new() { WorkerFailureWindow = TimeSpan.Zero }))
            .ParamName.ShouldBe(nameof(SqlDatabaseEngineOptions.WorkerFailureWindow));
        Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("sql-engine", new() { WorkerFailureWindow = DatabaseEngine.MaximumWorkerFailureWindow + TimeSpan.FromTicks(1) }))
            .ParamName.ShouldBe(nameof(SqlDatabaseEngineOptions.WorkerFailureWindow));
        Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("sql-engine", new() { WorkerFailureMinimumPasses = 0 }))
            .ParamName.ShouldBe(nameof(SqlDatabaseEngineOptions.WorkerFailureMinimumPasses));
        Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("sql-engine", new() { JournalSizeLimit = -1 }))
            .ParamName.ShouldBe(nameof(SqlDatabaseEngineOptions.JournalSizeLimit));
        Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("sql-engine", new() { CheckpointJournalSize = 1024 * 1024, JournalSizeLimit = 1024 }))
            .ParamName.ShouldBe(nameof(SqlDatabaseEngineOptions.JournalSizeLimit));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Workers: one stalled database leaves healthy lane passes at full pace")]
    [InlineData(DatabaseEngineWorkerKind.PageWriteBack, 20)]
    [InlineData(DatabaseEngineWorkerKind.WriteAheadFlush, 20)]
    [InlineData(DatabaseEngineWorkerKind.VersionPurge, 20)]
    [InlineData(DatabaseEngineWorkerKind.IndexMaintenance, 20)]
    [InlineData(DatabaseEngineWorkerKind.PageWriteBack, 150)]
    [InlineData(DatabaseEngineWorkerKind.VersionPurge, 150)]
    public async Task Run_OneDatabaseStalls_ShouldKeepOtherDatabasesAtFullPace(DatabaseEngineWorkerKind kind, int cadenceMilliseconds)
    {
        // Arrange: only the chosen worker has a short cadence. Checkpoints cannot supply progress.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.PageWriteBackInterval = kind == DatabaseEngineWorkerKind.PageWriteBack ? TimeSpan.FromMilliseconds(cadenceMilliseconds) : TimeSpan.FromHours(1);
        options.MaintenanceInterval = TimeSpan.FromMilliseconds(cadenceMilliseconds);
        options.Durability = kind == DatabaseEngineWorkerKind.WriteAheadFlush ? StorageCommitDurability.Grouped : StorageCommitDurability.Synchronous;
        options.GroupCommitWindow = TimeSpan.FromMilliseconds(cadenceMilliseconds);
        await using var engine = SqlDatabaseEngine.Create("isolated-lanes", options);
        var failing = await CreateAsync(engine, failingDatabaseName);
        var healthy = await CreateAsync(engine, healthyDatabaseName);
        var faults = strategy.Faults(failingDatabaseName);
        Task blockedWrite = Task.CompletedTask;
        Task? disposal = null;
        async Task InspectDisposalAsync()
        {
            // First prove resumption, then re-arm the same gate to retain the disposal/join proof.
            await blockedWrite.WaitAsync(_timeout);
            if (kind == DatabaseEngineWorkerKind.PageWriteBack)
            {
                await CheckpointPace.HoldPageWritesAsync((SqlPageWriteBackWorker)WorkerOf(engine, kind),
                    failing, faults, () => InsertAsync(failing, -1, 1));
            }
            else if (kind == DatabaseEngineWorkerKind.WriteAheadFlush)
            {
                faults.StallJournalFlushes();
                blockedWrite = DedicatedTestTask.Run(() => InsertAsync(failing, -1, 1));
            }
            else { faults.StallPurges(); }
            (await Eventually(() => faults.StalledPageWrites + faults.StalledJournalFlushes + faults.StalledPurges == 1)).ShouldBeTrue();
            disposal = DedicatedTestTask.Run(async () => await engine.DisposeAsync());
            (await Eventually(() => engine.State == EngineState.Disposed)).ShouldBeTrue();
            disposal.IsCompleted.ShouldBeFalse("engine disposal must join the held lane before closing storage");
        }
        long written = strategy.Faults(healthyDatabaseName).PageWrites;
        try
        {
            // Act: page writes and journal fsyncs stall inside DeviceFaults. Purge/index use
            // the dispatch hook, modeling an unbounded apply/storage latch without a new API.
            if (kind == DatabaseEngineWorkerKind.PageWriteBack)
            {
                var worker = (SqlPageWriteBackWorker)WorkerOf(engine, kind);
                await CheckpointPace.HoldPageWritesAsync(worker, failing, faults, () => InsertAsync(failing, 0, 1));
                await CheckpointPace.VerifyIsolationAsync(worker, failingDatabaseName, healthyDatabaseName, faults,
                    () => faults.StalledPageWrites, id => InsertAsync(healthy, id, 1), InspectDisposalAsync);
                strategy.Faults(healthyDatabaseName).PageWrites.ShouldBeGreaterThan(written);
            }
            else if (kind == DatabaseEngineWorkerKind.WriteAheadFlush)
            {
                faults.StallJournalFlushes();
                blockedWrite = DedicatedTestTask.Run(() => InsertAsync(failing, 0, 1));
                var worker = (SqlWriteAheadFlushWorker)WorkerOf(engine, kind);
                await CheckpointPace.VerifyIsolationAsync(worker, failingDatabaseName, healthyDatabaseName, faults,
                    () => faults.StalledJournalFlushes, id => InsertAsync(healthy, id, 1), InspectDisposalAsync);
            }
            else if (kind == DatabaseEngineWorkerKind.VersionPurge)
            {
                faults.StallPurges();
                var worker = (SqlVersionPurgeWorker)WorkerOf(engine, kind);
                worker.BeforeDatabase = database => { if (ReferenceEquals(database, failing)) { faults.BeforePurge(); } };
                await CheckpointPace.VerifyIsolationAsync(worker, failingDatabaseName, healthyDatabaseName, faults,
                    () => faults.StalledPurges, id => InsertAsync(healthy, id, 1), InspectDisposalAsync);
            }
            else
            {
                faults.StallPurges();
                var worker = (SqlIndexMaintenanceWorker)WorkerOf(engine, kind);
                var work = new ConcurrentQueue<int>();
                // Compaction is a documented stub. Exercise real I/O on its dispatched lane
                // through the existing hook, then pair each result with its collected visit.
                worker.BeforeDatabase = database =>
                {
                    if (ReferenceEquals(database, failing)) { faults.BeforePurge(); }
                    else if (ReferenceEquals(database, healthy)) { work.Enqueue(healthy.DataStorage.WriteBackDirtyPages(128)); }
                };
                await CheckpointPace.VerifyIsolationAsync(worker, failingDatabaseName, healthyDatabaseName, faults,
                    () => faults.StalledPurges, id => InsertAsync(healthy, id, 1), InspectDisposalAsync,
                    () => work.TryDequeue(out int units) ? units : 0);
            }
        }
        finally
        {
            faults.Clear();
            await blockedWrite.WaitAsync(_timeout);
            if (disposal is not null) { await disposal.WaitAsync(_timeout); }
        }
        // Assert: released work drains, and no database was failed or taken offline by a stall.
        (await Eventually(() => faults.StalledPageWrites == 0 && faults.StalledJournalFlushes == 0 && faults.StalledPurges == 0)).ShouldBeTrue();
        engine.OfflineDatabases.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - WAL lanes: collecting an older flush serves a later commit before self-help")]
    public async Task WriteAheadFlushWorker_CommitArrivesAfterDetachedFlush_ShouldFlushItBeforeSelfHelp()
    {
        // Arrange: a long window makes the worker's service observable through events, not timing.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        var options = Options(strategy);
        options.Durability = StorageCommitDurability.Grouped;
        options.GroupCommitWindow = TimeSpan.FromSeconds(5);
        using var commits = new GroupCommitRecorder();
        await using var engine = SqlDatabaseEngine.Create("late-flush", options);
        var database = await CreateAsync(engine, failingDatabaseName);
        var worker = (SqlWriteAheadFlushWorker)WorkerOf(engine, DatabaseEngineWorkerKind.WriteAheadFlush);
        var passes = new ConcurrentQueue<DatabaseWorkerPass>();
        worker.PassCompleted = passes.Enqueue;
        var duration = Stopwatch.StartNew();
        int rounds = 0;
        do
        {
            worker.WaitForLanes(_timeout).ShouldBeTrue();
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var registered = new ManualResetEventSlim();
            var onPending = database.DataStorage.OnCommitPending;
            int held = 0;
            Task first = Task.CompletedTask;
            Task second = Task.CompletedTask;
            worker.AfterDatabase = (current, result) =>
            {
                if (ReferenceEquals(current, database) && result.Units > 0
                    && Interlocked.CompareExchange(ref held, 1, 0) == 0)
                {
                    entered.Set();
                    release.Wait();
                }
            };
            int missed = commits.MissedCount(failingDatabaseName);
            int flushed = commits.FlushCount(failingDatabaseName);
            try
            {
                // Act: hold the old lane after it acknowledged the first commit. The next
                // registration's signal is consumed by a pass that finds the old lane running.
                first = DedicatedTestTask.Run(() => InsertAsync(database, rounds * 2, 1));
                entered.Wait(_timeout).ShouldBeTrue();
                await first.WaitAsync(_timeout);
                int before = passes.Count;
                database.DataStorage.OnCommitPending = () => { onPending?.Invoke(); registered.Set(); };
                second = DedicatedTestTask.Run(() => InsertAsync(database, rounds * 2 + 1, 1));
                registered.Wait(_timeout).ShouldBeTrue("the later commit must be registered before releasing the old lane");
                (await Eventually(() => passes.Skip(before).Any(pass => pass.Visits.Any(visit =>
                    visit.Database == failingDatabaseName && !visit.Attempted && visit.Reason == DatabaseWorkerPass.VisitReason.Running)))).ShouldBeTrue();
                release.Set();
                await second.WaitAsync(_timeout);
                worker.WaitForLanes(_timeout).ShouldBeTrue();
                // Assert: the flush worker, rather than the committer's timeout, served both.
                commits.MissedCount(failingDatabaseName).ShouldBe(missed);
                commits.FlushCount(failingDatabaseName).ShouldBeGreaterThanOrEqualTo(flushed + 2);
                rounds++;
            }
            finally
            {
                release.Set();
                worker.AfterDatabase = null;
                database.DataStorage.OnCommitPending = onPending;
                await Task.WhenAll(first, second).WaitAsync(_timeout);
                worker.WaitForLanes(_timeout).ShouldBeTrue();
            }
        }
        while ((duration.Elapsed < TimeSpan.FromMilliseconds(250) || rounds < 6) && duration.Elapsed < _timeout);
        worker.PassCompleted = null;
        rounds.ShouldBeGreaterThanOrEqualTo(6);
        worker.FailureCount.ShouldBe(0);
    }

    // Journal size used to exercise checkpoint lanes and failure retries.
    private const long paceJournalSize = 64 * 1024;

    // The worker failure minimum of passes and the journal cap are out of reach unless a test sets
    // them (owner decisions 25 and 42): the retry tests keep a database failing for seconds on purpose, and the pace
    // pace test observes its failures, retries and backoff skips.
    private static SqlDatabaseEngineOptions Options(FaultInjectingJournalSqlStorageStrategy strategy, TimeSpan? checkpoint = null, TimeSpan? writeBack = null) => new()
    {
        StorageStrategy = strategy,
        CheckpointInterval = checkpoint ?? TimeSpan.FromHours(1),
        PageWriteBackInterval = writeBack ?? TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1),
        WorkerFailureMinimumPasses = int.MaxValue,
        JournalSizeLimit = long.MaxValue,
    };

    private static DatabaseEngineWorker WorkerOf(SqlDatabaseEngine engine, DatabaseEngineWorkerKind kind)
        => engine.Workers.OfType<DatabaseEngineWorker>().Single(worker => worker.Kind == kind);

    private static async Task<SqlDatabase> CreateAsync(SqlDatabaseEngine engine, string name)
    {
        var database = await engine.CreateDatabaseAsync(name);
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, payload VARCHAR(200))");
        return database;
    }

    private static async Task InsertAsync(SqlDatabase database, int first, int count)
    {
        await using var session = await database.CreateSessionAsync();
        for (int id = first; id < first + count; id++)
        {
            await session.ExecuteAsync($"INSERT INTO t (id, payload) VALUES ({id}, '{new string('x', 150)}')");
        }
    }

    private static async Task WriteGroupedInsertsAsync(SqlDatabase database, int count)
    {
        await using var session = await database.CreateSessionAsync();
        for (int id = 0; id < count; id++)
        {
            await session.ExecuteAsync($"INSERT INTO t (id, payload) VALUES ({id}, 'grouped')");
        }

    }

    private static async Task<long> CountAsync(SqlDatabase database)
    {
        await using var session = await database.CreateSessionAsync();
        var result = await session.ExecuteAsync("SELECT COUNT(*) FROM t");
        var set = result.ShouldBeAssignableTo<DatabaseResultSet>().ShouldNotBeNull();
        await using (set)
        {
            await foreach (var row in set.GetRowsAsync())
            {
                return Convert.ToInt64(row.GetValue(0));
            }
        }

        throw new InvalidOperationException("COUNT(*) returned no row.");
    }

    private static bool Mentions(Exception? error, string text)
    {
        for (int depth = 0; error is not null && depth < 16; depth++, error = error.InnerException)
        {
            if (error.Message.Contains(text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Polls a condition the engine's workers make true, for at most the test timeout.
    private static async Task<bool> Eventually(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > _timeout)
            {
                return false;
            }

            await Task.Delay(10);
        }

        return true;
    }

    /// <summary>
    /// A registered worker whose first pass throws; later passes run until cancelled, so the
    /// failure stays recorded (no pass ran to its end) while the test reads the engine's state.
    /// </summary>
    private sealed class EscapingWorker : DatabaseEngineWorker
    {
        private int _runs;
        private int _stopped;

        public EscapingWorker()
            : base("escaping", DatabaseEngineWorkerKind.IndexMaintenance, TimeSpan.FromMilliseconds(10))
        {
        }

        public int Runs => Volatile.Read(ref _runs);

        public bool Stopped => Volatile.Read(ref _stopped) != 0;

        protected override void RunIterationCore(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _runs) == 1)
            {
                throw new InvalidOperationException("The worker's pass failed.");
            }

            cancellationToken.WaitHandle.WaitOne();
            Volatile.Write(ref _stopped, 1);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
