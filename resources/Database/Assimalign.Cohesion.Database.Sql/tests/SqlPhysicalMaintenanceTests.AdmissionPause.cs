using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Reclamation yields to paused journal admission and resumes after its checkpoint (#1283)")]
    public async Task RunBatch_JournalPaused_ShouldYieldThenReclaim()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("reclamation-pause", new()
        { CheckpointJournalSize = 0, CheckpointInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("paused", guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            await using var session = await database.CreateSessionAsync(guard.Token);
            await session.ExecuteAsync("CREATE TABLE retired(id INT)", cancellationToken: guard.Token);
            await session.ExecuteAsync("INSERT INTO retired VALUES(1)", cancellationToken: guard.Token);
            await session.ExecuteAsync("DROP TABLE retired", cancellationToken: guard.Token);
            var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
            gate.JournalSizeLimit = 2; database.DataStorage.CheckpointJournalSize = 1;
            using var outside = database.DataStorage.BeginTransaction("OutsideTest");
            gate.ObserveAdmissionPause().ShouldBeTrue();
            // The pump is held: discard its shared wake so this yield proves the storage due predicate.
            engine.CheckpointNeededSignal.Reset();
            int visits = 0;
            database.TableReclamation.BeforeBatch = (_, _) => Interlocked.Increment(ref visits);
            long before = database.TableReclamation.ReclaimedPages;
            try
            {
                // Act / Assert: the pending predicate yields before reclamation enters admission.
                await Task.Factory.StartNew(() => database.TableReclamation.RunBatch(guard.Token),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(guard.Token);
                visits.ShouldBeGreaterThan(0);
                database.TableReclamation.ReclaimedPages.ShouldBe(before);
                outside.Rollback(); database.Coordinator.Checkpoint(guard.Token);
                engine.CheckpointNeededSignal.Reset();
                database.DataStorage.CheckpointJournalSize = 0;
                database.TableReclamation.RunBatch(guard.Token);
                database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(before);
            }
            finally { database.TableReclamation.BeforeBatch = null; }
        });
    }

    /// <summary>
    /// A catalog pause after the last owner page is freed leaves the intent for the next pass.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Reclamation yields when its completion write meets a pending checkpoint")]
    public async Task RunBatch_CatalogPausedAfterFree_ShouldYieldThenCompleteAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("completion-pause", new()
        { CheckpointJournalSize = 0, CheckpointInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", token);
        await WithPausedMaintenanceAsync(engine, token, async () =>
        {
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE retired(id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO retired VALUES(1)", cancellationToken: token);
            await session.ExecuteAsync("DROP TABLE retired", cancellationToken: token);
            var (owner, intent) = database.Catalog.CaptureTableReclamations().Single();
            var storage = SqlTestCatalog.Storage(database);
            var gate = TransactionCheckpointInterlock.ForStorage(storage);
            using var events = new EventSourceRecorder(EventSource.GetSources().Single(source =>
                source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
            database.TableReclamation.AfterBatch = (id, reclaimed) =>
            {
                id.ShouldBe(owner);
                reclaimed.ShouldBeGreaterThan(0);
                gate.JournalSizeLimit = 2;
                gate.ObserveAdmissionPause().ShouldBeTrue();
            };
            try
            {
                // Act. The maintenance pump is held. Only this pass can remove the intent.
                await Task.Run(() => database.TableReclamation.RunBatch(token), token).WaitAsync(token);

                // Assert
                database.DataStorage.HasOwnerPages(owner).ShouldBeFalse();
                gate.IsAdmissionPaused.ShouldBeTrue();
                events.Events.Count(e => e.EventId == 25 && Equals(e.Payload![0], storage.Name.ToString())).ShouldBe(1);
                database.Catalog.IsCurrentTableReclamation(owner, intent).ShouldBeTrue();
                database.TableReclamation.AfterBatch = null;
                gate.JournalSizeLimit = long.MaxValue;
                gate.TryCheckpoint(TimeSpan.FromSeconds(10), token).ShouldBeTrue();
                engine.CheckpointNeededSignal.Reset();
                database.TableReclamation.RunBatch(token);
                database.Catalog.CaptureTableReclamations().ShouldBeEmpty();
            }
            finally { database.TableReclamation.AfterBatch = null; gate.JournalSizeLimit = 0; }
        });
    }

    /// <summary>
    /// A rewrite resumes at the next copy bracket without replaying the first chunk.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A table rewrite waits between copy chunks and copies each row once")]
    public async Task ExecuteAsync_RewritePausedAfterChunk_ShouldContinueFromNextRowAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = SqlDatabaseEngine.Create("rewrite-pause", new()
        { CheckpointJournalSize = 0, CheckpointInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("typed", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        SeedRaw(database, [1], 130);
        database.Coordinator.Checkpoint(token);
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        using var holder = database.DataStorage.BeginTransaction("HoldRewriteCheckpoint");
        using var events = new EventSourceRecorder(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
        var copied = new List<long>();
        SqlPlanExecutor.RewriteStage = (stage, processed) =>
        {
            if (stage != "Copied") { return; }
            copied.Add(processed);
            if (copied.Count != 1) { return; }
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        };
        try
        {
            // Act
            var rewrite = writer.ExecuteAsync("ALTER TABLE items ALTER COLUMN v TYPE BIGINT", cancellationToken: token).AsTask();
            while (!events.Events.Any(e => e.EventId == 25 && Equals(e.Payload![0], database.DataStorage.Name.ToString())))
            {
                if (rewrite.IsCompleted) { await rewrite; break; }
                await Task.Delay(1, token);
            }
            rewrite.IsCompleted.ShouldBeFalse();
            copied.ShouldHaveSingleItem().ShouldBe(64);
            gate.JournalSizeLimit = long.MaxValue;
            holder.Rollback();
            database.Coordinator.Checkpoint(token);

            // Assert
            (await rewrite.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            copied.ShouldBe(new long[] { 64, 128, 130 });
            (await RowsAsync(writer, "SELECT COUNT(*) FROM items WHERE v=1", token)).Single()[0].ShouldBe(130L);
        }
        finally { SqlPlanExecutor.RewriteStage = null; gate.JournalSizeLimit = 0; }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Forced copy checkpoints bypass their own admission pause (#1283)")]
    public async Task ExecuteAsync_ForcedCopyCheckpointWhilePaused_ShouldDrainAndAdmitItsNextBracket()
    {
        // Arrange: a small internal copy threshold exercises the real copy/checkpoint loop.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var builder = Builder(new());
        builder.Options.CheckpointJournalSize = 0; builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token, "CREATE TABLE items (Value INT NOT NULL)");
        SeedRaw(database, [1], 128); database.Coordinator.Checkpoint(guard.Token);
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        gate.JournalSizeLimit = 0;
        database.DataStorage.CheckpointJournalSize = 1;
        void DeferReleaseCheckpoint() => CheckpointLoad.SetBeforeCheckpoint(database.Coordinator,
            _ => throw new StorageTransactionException("release deliberately pending"));
        DeferReleaseCheckpoint();
        var worker = engine.Workers.OfType<SqlCheckpointWorker>().Single();
        worker.BeforeCheckpoint = _ => throw new StorageTransactionException("worker deliberately pending");
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, guard.Token);
        var statement = new SqlStatementContext(transaction, database.Coordinator, provisioningSchema: "typed",
            provisioningProgress: (_, _) => { }, checkpointCopy: true);
        statement.ConfigureCopyCheckpoint(1);
        var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        int paused = 0, forced = 0;
        SqlPlanExecutor.RewriteStage = (stage, _) =>
        {
            if (stage == "CopyCommitted")
            {
                // The release checkpoint was deferred. Arm admission only after
                // this bracket entered, then let its explicit checkpoint resume it.
                gate.JournalSizeLimit = 2;
                gate.ObserveAdmissionPause().ShouldBeTrue(); paused++;
                CheckpointLoad.SetBeforeCheckpoint(database.Coordinator, null);
            }
            if (stage == "CopyCheckpointed") { forced++; gate.JournalSizeLimit = 0; DeferReleaseCheckpoint(); }
        };
        try
        {
            // Act
            var plan = new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql("CREATE INDEX ix ON items(Value)").Statement.SqlExpression);
            await executor.ExecuteAsync(plan, statement, guard.Token);
            // Assert: forced checkpoint can run while paused and subsequent brackets make progress.
            paused.ShouldBeGreaterThan(0); forced.ShouldBeGreaterThan(0);
            gate.IsAdmissionPaused.ShouldBeFalse(); database.IsOffline.ShouldBeFalse();
        }
        finally
        {
            SqlPlanExecutor.RewriteStage = null;
            worker.BeforeCheckpoint = null;
            CheckpointLoad.SetBeforeCheckpoint(database.Coordinator, null);
            gate.JournalSizeLimit = 0;
            database.DataStorage.CheckpointJournalSize = 0;
            database.Coordinator.Checkpoint(guard.Token);
            await database.Coordinator.RollbackAsync(transaction, CancellationToken.None);
        }
    }
}
