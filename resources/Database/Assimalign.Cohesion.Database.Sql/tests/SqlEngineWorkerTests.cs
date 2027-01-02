using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Tests;

/// <summary>
/// Tests for the engine-owned background workers: they spawn with the engine
/// (create → use → dispose; no claim handshake, no external scheduler), the
/// checkpointer advances the redo point while foreground work runs, grouped
/// commits ride the write-ahead flush worker, and everything quiesces on dispose —
/// identical behavior embedded or hosted (R10), because nothing outside the engine
/// participates.
/// </summary>
public sealed class SqlEngineWorkerTests : IDisposable
{
    private readonly string _rootPath;

    public SqlEngineWorkerTests()
    {
        _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-sql-workers", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup
            }
        }
    }

    private static async Task<int> CountRowsAsync(SqlDatabaseSession session)
    {
        var result = await session.ExecuteAsync("SELECT id FROM t");
        var resultSet = result.ShouldBeAssignableTo<DatabaseResultSet>();

        int count = 0;
        await foreach (var _ in resultSet!.GetRowsAsync())
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// Verifies the worker checkpoint against the redo point on page zero
    /// using the open files while the database is idle.
    /// </summary>
    private async Task WaitForCheckpointAsync(SqlDatabase database)
    {
        var journal = database.DataStorage.WriteAheadJournal;
        long deadline = Environment.TickCount64 + 15_000;
        // A worker can checkpoint with a logical writer in flight. Its small
        // commit can then fit beside that checkpoint in the same sector.
        while (Environment.TickCount64 < deadline && (journal.Length is 0 or >= 512
            || database.DataStorage.JournalBytesRetained != 0 || journal.DurableLsn < journal.LastLsn))
        {
            await Task.Delay(50);
        }

        journal.Length.ShouldBeLessThan(512);
        var files = DatabaseFileNames.GetFiles(Path.Combine(_rootPath, database.Name.ToString().ToLowerInvariant()), "sql");
        using var data = HeldFile.Open(files.Data);
        using var log = HeldFile.Open(files.Journal);
        using var reader = SqlStorage.Open(data, log, new MemoryStream(), checkpointOnOpen: false);
        var checkpoint = reader.WriteAheadJournal.ReadAll().ShouldHaveSingleItem();
        checkpoint.Type.ShouldBe(JournalRecordType.Checkpoint);
        checkpoint.Lsn.ShouldBe(journal.DurableLsn);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Workers: The engine exposes the six-worker inventory from creation")]
    public async Task Workers_OnCreation_ShouldExposeTheFullInventory()
    {
        // Arrange / Act
        await using var engine = SqlDatabaseEngine.Create("inventory", new SqlDatabaseEngineOptions());

        // Assert: one worker per kind, observable (name/kind/cadence) from creation.
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(database.DataStorage);
        engine.Workers.Count.ShouldBe(6);
        engine.Workers.Select(worker => worker.Kind).Distinct().Count().ShouldBe(6);

        foreach (var worker in engine.Workers)
        {
            worker.Name.ShouldStartWith("inventory/");
            worker.Interval.ShouldBeGreaterThan(TimeSpan.Zero);
        }

        // Inspect one explicit pass of each storage worker independently of its pump.
        using var signal = new ManualResetEventSlim();
        var flush = new SqlWriteAheadFlushWorker(engine, signal);
        var writeBack = new SqlPageWriteBackWorker(engine);
        var checkpoint = new SqlCheckpointWorker(engine);
        await using var flushLifetime = CheckpointPace.Own(flush);
        await using var writeBackLifetime = CheckpointPace.Own(writeBack);
        await using var checkpointLifetime = CheckpointPace.Own(checkpoint);
        DatabaseWorkerPass? observed = null;
        flush.PassCompleted = writeBack.PassCompleted = checkpoint.PassCompleted = pass => observed = pass;
        foreach (var worker in new DatabaseEngineWorker[] { flush, writeBack, checkpoint })
        {
            observed = null;
            worker.RunIteration(CancellationToken.None).ShouldBeTrue();
            observed.ShouldNotBeNull().Visits.ShouldHaveSingleItem().Database.ShouldBe("app");
        }
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Run exits both provisioning waits while stop callbacks are running")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_ParkedProvisioningWorker_ShouldStopDuringCancellation(bool buildComplete)
    {
        await using var engine = SqlDatabaseEngine.Create("provisioning-stop", new SqlDatabaseEngineOptions());
        var worker = new SqlProvisioningWorker(engine);
        if (buildComplete) { worker.CompleteBuild(); }
        try
        {
            await AssertStopsDuringCancellationAsync(worker);
        }
        finally
        {
            await SqlDatabaseEngine.ReleaseRefusedWorkerAsync(worker);
        }
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Run exits a checkpoint wait while stop callbacks are running")]
    public async Task Run_ParkedCheckpointWorker_ShouldStopDuringCancellation()
    {
        // The normal one-second poll would end the wait inside the five-second callback.
        using var worker = new ObservedCheckpointWorker { PollTimeout = TimeSpan.FromMinutes(1) };
        await AssertStopsDuringCancellationAsync(worker);
    }

    private static async Task AssertStopsDuringCancellationAsync(DatabaseEngineWorker worker)
    {
        using var stop = new CancellationTokenSource();
        var caller = new SqlBindingCaller(() =>
        {
            worker.Run(stop.Token);
            return Task.CompletedTask;
        });
        bool stoppedDuringCallback = false;
        try
        {
            // The caller's synchronization context observes entry into the blocking wait.
            // Register last so this callback runs before any wake callback the wait installed.
            (await caller.WaitUntilBlockedAsync()).ShouldBeTrue();
            using var registration = stop.Token.Register(() =>
                stoppedDuringCallback = caller.Completion.Wait(TimeSpan.FromSeconds(5)));
            stop.Cancel();
        }
        finally
        {
            // The bounded callback also lets a pulse-dependent implementation finish and join.
            stop.Cancel();
            (await caller.JoinAsync()).ShouldBeNull();
        }
        stoppedDuringCallback.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Checkpoint worker: The engine-owned checkpointer advances the redo point and keeps data recoverable")]
    public async Task CheckpointWorker_SelfScheduled_ShouldAdvanceTheRedoPointAndPreserveData()
    {
        // Arrange: a fast checkpoint cadence so the engine's own checkpoint loop —
        // spawned at creation, no host anywhere — lands passes during the test.
        var engine = SqlDatabaseEngine.Create("ckpt", new SqlDatabaseEngineOptions
        {
            RootPath = _rootPath,
            CheckpointInterval = TimeSpan.FromMilliseconds(100),
        });

        var database = await engine.CreateDatabaseAsync("wal");
        await using (var session = await database.CreateSessionAsync())
        {
            await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)");

            for (int i = 0; i < 20; i++)
            {
                await session.ExecuteAsync($"INSERT INTO t (id) VALUES ({i})");
            }
        }

        // Act / Assert: within a bounded wait the checkpointer retires the
        // journal prefix containing the commits' full-page images.
        await WaitForCheckpointAsync(database);

        // And the data survives disposal + a fresh engine over the same files.
        await engine.DisposeAsync();

        await using var reopened = SqlDatabaseEngine.Create("ckpt", new SqlDatabaseEngineOptions { RootPath = _rootPath });
        var reopenedDatabase = await reopened.OpenDatabaseAsync("wal");
        await using var verify = await reopenedDatabase.CreateSessionAsync();

        (await CountRowsAsync(verify)).ShouldBe(20);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Checkpoint worker: An active transaction never faults the engine — busy storage is skipped and retried")]
    public async Task CheckpointWorker_WithActiveTransaction_ShouldSkipBusyStorageAndRetry()
    {
        // Arrange: fast cadence, so passes land while the transaction is open.
        await using var engine = SqlDatabaseEngine.Create("busy", new SqlDatabaseEngineOptions
        {
            RootPath = _rootPath,
            CheckpointInterval = TimeSpan.FromMilliseconds(50),
        });

        var database = await engine.CreateDatabaseAsync("busy-db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)");

        var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("INSERT INTO t (id) VALUES (1)");

        // Act: hold the transaction across several checkpoint intervals — passes
        // must skip the busy storage without faulting the engine.
        await Task.Delay(300);
        engine.State.ShouldBe(EngineState.Running);

        await transaction.CommitAsync();

        // Assert: with the transaction resolved, a later pass advances the redo point.
        await WaitForCheckpointAsync(database);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Grouped durability on memory is rejected at database creation")]
    public async Task GroupedCommits_OnMemory_ShouldRejectDatabaseCreation()
    {
        // Pre-#1018 this test asserted prompt grouped commits on memory because
        // durability silently degraded; explicit Grouped must now fail at open.
        await using var engine = SqlDatabaseEngine.Create("grouped", new SqlDatabaseEngineOptions
        {
            Durability = StorageCommitDurability.Grouped,
            GroupCommitWindow = TimeSpan.FromSeconds(10),
        });

        var failure = await Should.ThrowAsync<NotSupportedException>(async () => await engine.CreateDatabaseAsync("grouped-db"));
        failure.Message.ShouldContain("SqlStorage (grouped-db)");
        failure.Message.ShouldContain(nameof(StorageCommitDurability.Grouped));
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Embedded parity: A hostless engine checkpoints and flushes with no composition at all (R10)")]
    public async Task EmbeddedEngine_WithNoHost_ShouldCheckpointAndFlushViaEngineOwnedWorkers()
    {
        // Arrange: no host, no application, no server — the engine's own loops are
        // the only scheduler that exists. Grouped durability + a fast checkpoint
        // cadence make their effects observable from the outside.
        var engine = SqlDatabaseEngine.Create("embedded", new SqlDatabaseEngineOptions
        {
            RootPath = _rootPath,
            Durability = StorageCommitDurability.Grouped,
            GroupCommitWindow = TimeSpan.FromMilliseconds(5),
            CheckpointInterval = TimeSpan.FromMilliseconds(100),
            PageWriteBackInterval = TimeSpan.FromMilliseconds(50),
        });

        var database = await engine.CreateDatabaseAsync("embedded-db");
        await using (var session = await database.CreateSessionAsync())
        {
            await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)");

            for (int i = 0; i < 10; i++)
            {
                await session.ExecuteAsync($"INSERT INTO t (id) VALUES ({i})");
            }
        }

        // Act / Assert: within a bounded wait the engine-owned checkpointer
        // advances the redo point. Durability works in the background with no host at all.
        await WaitForCheckpointAsync(database);

        // Dispose (quiesces the workers), then prove the data recovered by a fresh
        // engine.
        await engine.DisposeAsync();

        await using var reopened = SqlDatabaseEngine.Create("embedded", new SqlDatabaseEngineOptions { RootPath = _rootPath });
        var reopenedDatabase = await reopened.OpenDatabaseAsync("embedded-db");
        await using var verify = await reopenedDatabase.CreateSessionAsync();

        (await CountRowsAsync(verify)).ShouldBe(10);
    }
}
