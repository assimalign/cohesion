using System;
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
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Reclamation checkpoints: one-byte checkpoint size permits a complete dropped-owner drain")]
    public async Task RunBatch_OneByteCheckpoint_ShouldFinishDroppedTable()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var builder = Builder(new CrashCaptureSqlStorageStrategy());
        builder.Options.CheckpointJournalSize = 1;
        builder.Options.CheckpointInterval = TimeSpan.FromDays(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        // A one-byte trigger can pause between reservation and publication.
        // Let the checkpoint lane finish both before parking the workers.
        await using var session = await database.CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("CREATE TABLE retired(payload TEXT)", cancellationToken: guard.Token);
        database.Catalog.TryGetTable("dbo", "retired", out var table).ShouldBeTrue();
        database.Coordinator.Checkpoint(guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            SeedOwner(database, table, [new string('x', 7000)], 96);
            // The raw seed brackets can pause admission. The checkpoint pump is parked.
            database.Coordinator.Checkpoint(guard.Token);
            await session.ExecuteAsync("DROP TABLE retired", cancellationToken: guard.Token);
            long reclaimed = database.TableReclamation.ReclaimedPages;
            int emptyBatches = 0;
            database.TableReclamation.AfterBatch = (_, pages) =>
            {
                if (pages == 0) { emptyBatches++; }
            };
            database.TableReclamation.Request();

            // Act: each cycle finishes a checkpoint, consumes its wake, then polls reclamation.
            for (int cycle = 0; cycle < 8 && database.Catalog.CaptureTableReclamations().Length != 0; cycle++)
            {
                database.Coordinator.Checkpoint(guard.Token);
                engine.CheckpointNeededSignal.Reset();
                database.TableReclamation.RunBatch(guard.Token);
            }

            // Assert
            database.TableReclamation.HasWork.ShouldBeFalse();
            await ReclamationWait.WaitDoneAsync(database, [table.ObjectId], guard.Token);
            database.TableReclamation.ReclaimedPages.ShouldBe(reclaimed + 96);
            emptyBatches.ShouldBe(1, "catalog admission must retry without another empty data bracket");
            database.DataStorage.GetOwnerPageCount(table.ObjectId).ShouldBe(0);
            database.IsOffline.ShouldBeFalse();
        });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Due batch release hands off BEGIN or wakes an ungated busy retry (#1283)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunBatch_DueRelease_ShouldCheckpointOrWakeBusyRetry(bool outsideBusy)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var builder = Builder(new CrashCaptureSqlStorageStrategy());
        builder.Options.CheckpointJournalSize = 0;
        builder.Options.CheckpointInterval = TimeSpan.FromDays(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            await using var session = await database.CreateSessionAsync(guard.Token);
            await session.ExecuteAsync("CREATE TABLE retired(payload TEXT)", cancellationToken: guard.Token);
            database.Catalog.TryGetTable("dbo", "retired", out var table).ShouldBeTrue();
            SeedOwner(database, table, [new string('x', 7000)], 128);
            await session.ExecuteAsync("DROP TABLE retired", cancellationToken: guard.Token);
            database.Coordinator.Checkpoint(guard.Token);
            database.DataStorage.CheckpointJournalSize = 64 * 1024;
            var worker = engine.Workers.OfType<SqlCheckpointWorker>().Single();
            int deferrals = 0, commits = 0;
            StorageTransaction? outside = null;
            database.TableReclamation.BeforeBatchCommit = (_, _) =>
            {
                engine.CheckpointNeededSignal.IsSet.ShouldBeTrue();
                engine.CheckpointNeededSignal.Reset(); // Worker consumed the crossing wake.
                if (outsideBusy)
                {
                    // The worker cannot checkpoint a gated reclamation bracket. Only the
                    // deliberately ungated bracket below can make the releasing attempt busy.
                    // The engine starts its workers without a caller's flow, so this one has none either.
                    Task<bool> poll;
                    using (ExecutionContext.SuppressFlow())
                    {
                        poll = Task.Factory.StartNew(() => PollCheckpoint(worker, database, TimeSpan.FromDays(1), guard.Token),
                            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                    poll.GetAwaiter().GetResult().ShouldBeFalse();
                    deferrals++;
                    outside = database.DataStorage.BeginTransaction("OutsideTest");
                }
            };
            database.TableReclamation.AfterBatch = (_, _) => commits++;
            using var recorder = new Assimalign.Cohesion.Testing.EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Verbose);
            var source = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage");
            using var checkpoints = new Assimalign.Cohesion.Testing.EventSourceRecorder(source, EventLevel.Verbose);
            try
            {
                // Act / Assert: a normal release wakes the lane to finish BEGIN.
                // Busy release wakes a retry. Idle polls cannot open another bracket or add WAL.
                for (int cycle = 0; cycle < 2; cycle++)
                {
                    engine.CheckpointNeededSignal.Reset();
                    database.TableReclamation.Request();
                    database.TableReclamation.RunBatch(guard.Token);
                    commits.ShouldBe(cycle + 1);
                    if (outsideBusy)
                    {
                        engine.CheckpointNeededSignal.IsSet.ShouldBeTrue();
                        engine.CheckpointNeededSignal.Reset();
                        long length = database.DataStorage.JournalLength;
                        for (int poll = 0; poll < 8; poll++) { database.TableReclamation.RunBatch(guard.Token); }
                        engine.CheckpointNeededSignal.IsSet.ShouldBeFalse();
                        database.DataStorage.JournalLength.ShouldBe(length);
                        commits.ShouldBe(cycle + 1);
                        outside!.Rollback(); outside = null;
                        PollCheckpoint(worker, database, TimeSpan.FromDays(1), guard.Token).ShouldBeTrue();
                    }
                    else
                    {
                        engine.CheckpointNeededSignal.IsSet.ShouldBeTrue();
                        engine.CheckpointNeededSignal.Reset();
                        long lsn = database.DataStorage.WriteAheadJournal.LastLsn;
                        database.DataStorage.JournalBytesSinceCheckpoint.ShouldBe(0);
                        database.DataStorage.JournalBytesRetained.ShouldBeGreaterThan(0);
                        using (TransactionCheckpointInterlock.ForStorage(database.DataStorage).Enter("Probe")) { }
                        PollCheckpoint(worker, database, TimeSpan.FromDays(1), guard.Token).ShouldBeTrue();
                        database.DataStorage.WriteAheadJournal.LastLsn.ShouldBe(lsn);
                        database.DataStorage.JournalBytesRetained.ShouldBe(0);
                        engine.CheckpointNeededSignal.IsSet.ShouldBeFalse();
                    }
                    database.DataStorage.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
                }
                deferrals.ShouldBe(outsideBusy ? 2 : 0);
                checkpoints.Events.Count(e => e.EventId == 6 && Equals(e.Payload![0], (string)database.DataStorage.Name)
                    && Equals(e.Payload![1], "Success")).ShouldBe(2);
                var busyBrackets = checkpoints.Events.Where(e => e.EventId == 19 && Equals(e.Payload![0], (string)database.DataStorage.Name)).ToArray();
                busyBrackets.Length.ShouldBe(outsideBusy ? 2 : 0);
                busyBrackets.ShouldAllBe(e => Equals(e.Payload![1], "OutsideTest"));
                var yields = recorder.Events.Where(e => e.EventId == 19).ToArray();
                yields.Length.ShouldBe(outsideBusy ? 16 : 0);
                yields.ShouldAllBe(e => e.EventName == "TableReclamationYielded");
                if (outsideBusy)
                {
                    yields[0].PayloadNames.ShouldBe(["engineName", "database", "objectId"]);
                    yields[0].Payload.ShouldBe([engine.Name, "typed", table.ObjectId]);
                }
                recorder.Events.ShouldNotContain(e => e.EventId == 0);
                checkpoints.Events.ShouldNotContain(e => e.EventId == 0);
            }
            finally
            {
                outside?.Rollback();
                database.TableReclamation.BeforeBatchCommit = null;
                database.TableReclamation.AfterBatch = null;
            }
        });
    }
}
