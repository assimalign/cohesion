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
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    // Exercise the existing checkpointer's due/checkpoint path without its clock.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Checkpoint")]
    private static extern bool PollCheckpoint(SqlCheckpointWorker worker, SqlDatabase database, TimeSpan interval, CancellationToken token);

    private static void SeedOwner(SqlDatabase database, SqlCatalogTable table, object?[] values, int count)
    {
        byte[] record = SqlRowCodec.Encode(table, values, TransactionSequence.None);
        for (int first = 0; first < count; first += 64)
        {
            using var bracket = database.DataStorage.BeginTransaction();
            for (int row = first; row < Math.Min(first + 64, count); row++)
            { database.DataStorage.InsertRow(bracket, table.ObjectId, record); }
            bracket.Commit();
        }
    }

    private static async Task WithPausedMaintenanceAsync(SqlDatabaseEngine engine, CancellationToken token, Func<Task> action)
    {
        using var release = new ManualResetEventSlim();
        var purgeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var purge = WorkerPumpObservation.Create(engine.Workers.OfType<SqlVersionPurgeWorker>().Single(), _ => { },
            _ => { purgeEntered.TrySetResult(); release.Wait(token); });
        using var checkpoint = WorkerPumpObservation.Create(engine.Workers.OfType<SqlCheckpointWorker>().Single(), _ => { },
            _ => { checkpointEntered.TrySetResult(); release.Wait(token); });
        try
        {
            engine.UndoDeferredSignal.Set();
            engine.CheckpointNeededSignal.Set();
            var entered = Task.WhenAll(purgeEntered.Task, checkpointEntered.Task);
            while (!entered.IsCompleted)
            {
                // A worker may still be completing a pass that consumes the first wake.
                engine.UndoDeferredSignal.Set();
                engine.CheckpointNeededSignal.Set();
                await Task.WhenAny(entered, Task.Delay(1, token));
                token.ThrowIfCancellationRequested();
            }
            await entered;
            engine.CheckpointNeededSignal.Reset();
            await action();
        }
        finally { release.Set(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Reclamation yields every owner bracket to a due or pending checkpoint")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunBatch_DueCheckpoint_ShouldBoundJournalAndFinish(bool pendingOnly)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = Builder(storage);
        builder.Options.CheckpointJournalSize = 0;
        builder.Options.CheckpointInterval = TimeSpan.FromDays(1);
        await using var engine = await builder.BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await WithPausedMaintenanceAsync(engine, guard.Token, async () =>
        {
            await using var session = await database.CreateSessionAsync(guard.Token);
            long pages = 0;
            for (int owner = 0; owner < 8; owner++)
            {
                await session.ExecuteAsync($"CREATE TABLE retired{owner}(payload TEXT)", cancellationToken: guard.Token);
                database.Catalog.TryGetTable("dbo", $"retired{owner}", out var table).ShouldBeTrue();
                SeedOwner(database, table, [new string('x', 7000)], 128);
                pages += database.DataStorage.GetOwnerPages(table.ObjectId).Count;
                await session.ExecuteAsync($"DROP TABLE retired{owner}", cancellationToken: guard.Token);
            }
            database.Coordinator.Checkpoint(guard.Token);
            const long threshold = 1024 * 1024;
            database.DataStorage.CheckpointJournalSize = threshold;
            long reclaimed = database.TableReclamation.ReclaimedPages;
            long peak = 0;
            int batches = 0;
            var source = EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Storage");
            using var checkpoints = new Assimalign.Cohesion.Testing.EventSourceRecorder(source, EventLevel.Verbose);
            database.TableReclamation.BeforeBatchCommit = (_, _) =>
            { peak = Math.Max(peak, database.DataStorage.JournalLength); };
            database.TableReclamation.AfterBatch = (_, _) =>
            { batches++; peak = Math.Max(peak, database.DataStorage.JournalLength); };
            try
            {
                // Act: a pending wake below the size threshold still yields before admission.
                if (pendingOnly)
                {
                    engine.CheckpointNeededSignal.Set();
                    database.TableReclamation.Request();
                    database.TableReclamation.RunBatch(guard.Token);
                    batches.ShouldBe(0);
                }
                var retired = database.Catalog.GetPendingTableReclamations();
                var worker = engine.Workers.OfType<SqlCheckpointWorker>().Single();
                database.TableReclamation.Request();
                while (database.Catalog.CaptureTableReclamations().Length != 0)
                {
                    guard.Token.ThrowIfCancellationRequested();
                    // The pump is paused. A crossing must have run BEGIN at
                    // release. Drive the lane before another reclamation visit.
                    engine.CheckpointNeededSignal.Reset();
                    database.TableReclamation.RunBatch(guard.Token);
                    database.DataStorage.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
                    if (engine.CheckpointNeededSignal.IsSet)
                    {
                        PollCheckpoint(worker, database, TimeSpan.FromDays(1), guard.Token).ShouldBeTrue();
                    }
                }
                await ReclamationWait.WaitDoneAsync(database, retired, guard.Token);

                // Assert: sample each actual BEGIN, including commit WAL.
                var completed = checkpoints.Events.Where(e => e.EventId == 6 && Equals(e.Payload![0], (string)database.DataStorage.Name)
                    && Equals(e.Payload![1], "Success")).ToArray();
                foreach (var checkpoint in checkpoints.Events.Where(e => e.EventId == 5 && Equals(e.Payload![0], (string)database.DataStorage.Name)))
                { peak = Math.Max(peak, (long)checkpoint.Payload![2]!); }
                long overshoot = 32L * 2 * (Page.Size + 46) + 152;
                peak.ShouldBeLessThanOrEqualTo(threshold + overshoot);
                completed.Length.ShouldBeGreaterThan(0);
                checkpoints.Events.ShouldNotContain(e => e.EventId == 0);
                batches.ShouldBeGreaterThan(0);
                database.TableReclamation.ReclaimedPages.ShouldBe(reclaimed + pages);
                database.IsOffline.ShouldBeFalse();
                _output.WriteLine($"reclaim pages={pages}; peak={peak}; bound={threshold + overshoot}; release checkpoints={completed.Length}; batches={batches}");
            }
            finally { database.TableReclamation.BeforeBatchCommit = null; database.TableReclamation.AfterBatch = null; }
        });
    }
}
