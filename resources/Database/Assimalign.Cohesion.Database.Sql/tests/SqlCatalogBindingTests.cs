using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Catalog.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using TransactionEvents = Assimalign.Cohesion.Testing.EventSourceRecorder;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises cold catalog lookups inside a coordinated statement while a writer waits for a grant or admission.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCatalogBindingTests
{
    /// <summary>
    /// DELETE must be able to recover the live index binding before releasing the table to DROP INDEX.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - DELETE rebuilds a cold index binding under the gate while DROP INDEX waits")]
    public async Task ExecuteAsync_IndexDropWaiting_ShouldRebindInsideDeleteAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        // Bound the whole exercise, including teardown if a synchronous monitor acquisition wedges.
        await Task.Run(() => ExerciseBindingAsync(waitForSequence: false, token), token).WaitAsync(token);
    }

    /// <summary>
    /// A sequence reservation waiting outside the catalog monitor must let DELETE bind its index.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - DELETE rebuilds a cold index binding while a sequence waits for catalog admission")]
    public async Task ExecuteAsync_SequenceReservationWaiting_ShouldRebindInsideDeleteAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await Task.Run(() => ExerciseBindingAsync(waitForSequence: true, token), token).WaitAsync(token);
    }

    /// <summary>
    /// An apply can read the image while a catalog writer queues for the very same gate.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A catalog writer waiting on the apply gate leaves cold reads free")]
    public async Task CaptureSnapshot_SameStorageWriterQueued_ShouldReadInsideApplyAsync()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var storage = SqlTestCatalog.CreateStorage("shared-gate");
        await using var coordinator = new TransactionCoordinator(storage, storage.WriteAheadJournal, new SqlTransactionRecordSpace(storage))
        { GuardIndependentWrites = true };
        var catalog = SqlTestCatalog.Open(storage);
        await catalog.CreateSchemaAsync(new SqlCatalogNamespace("dbo"), token);
        var table = await catalog.CreateTableAsync("dbo", "t",
            [new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int64), false)], cancellationToken: token);
        foreach (string name in new[] { "ix_z", "ix_a" })
        {
            var tree = await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId, new IndexDefinition(name));
            await catalog.CreateIndexAsync(new SqlCatalogIndex(table.ObjectId, name, ["id"], false), [tree], token);
        }
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var applying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var creating = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var apply = DedicatedTestTask.Run(async () => await coordinator.ApplyStatementAsync<bool>(transaction, async _ =>
        {
            applying.SetResult();
            await WaitForGateAsync(creating.Task, token);
            var snapshot = catalog.CaptureSnapshot();
            token.ThrowIfCancellationRequested();
            snapshot.Sequences.ShouldBeEmpty();
            snapshot.Tables.ShouldHaveSingleItem().ShouldBeSameAs(table);
            catalog.TryGetTable("dbo", "t", out var found).ShouldBeTrue();
            found.ShouldBeSameAs(table);
            catalog.GetIndexes(table.ObjectId).Count.ShouldBe(2);
            catalog.GetIndexRegistrations().Count.ShouldBe(2);
            catalog.GetPlanningIndexes(table.ObjectId).Select(index => index.Name).ShouldBe(["ix_a", "ix_z"]);
            return true;
        }, durable: false, token), token);
        await applying.Task.WaitAsync(token);
        var writer = DedicatedTestTask.Run(async () =>
            await catalog.CreateSequenceIfAbsentAsync("dbo", "s", () =>
            {
                creating.SetResult(Thread.CurrentThread);
                return new();
            }, false, token), token);

        // Assert
        await Task.WhenAll(apply, writer).WaitAsync(token);
        await coordinator.RollbackAsync(transaction, token);
        catalog.CaptureSnapshot().Sequences.ShouldHaveSingleItem().Name.ShouldBe("s");
    }

    /// <summary>
    /// A busy catalog gate cannot stop an unrelated DELETE from rebuilding its binding.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - DELETE rebuilds a cold binding while CREATE SEQUENCE waits for a busy gate")]
    public async Task ExecuteAsync_BusyCatalogGate_ShouldRebindInsideDeleteAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await Task.Run(() => ExerciseBindingAsync(false, token, busyGate: true), token).WaitAsync(token);
    }

    // Both callbacks precede synchronous CREATE SEQUENCE admission with no ownership grant to acquire.
    private static async Task WaitForGateAsync(Task<Thread> creating, CancellationToken token)
    {
        var thread = await creating.WaitAsync(token);
        while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0) { await Task.Delay(1, token); }
    }

    private static async Task ExerciseBindingAsync(bool waitForSequence, CancellationToken token, bool busyGate = false)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("catalog-binding", new()
        {
            CheckpointJournalSize = 0,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1)
        });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        await writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: token);
        await writer.ExecuteAsync("INSERT INTO items VALUES(1)", cancellationToken: token);
        if (waitForSequence) { await writer.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token); }
        var table = database.Catalog.Tables.ShouldHaveSingleItem();
        var executor = new SqlQueryExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        var coordinator = database.Coordinator;
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        using var holder = database.DataStorage.BeginTransaction("HoldDeleteCheckpoint");
        using var events = new TransactionEvents(EventSource.GetSources().Single(source =>
            source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);
        var catalogGate = TransactionCheckpointInterlock.ForStorage(SqlTestCatalog.Storage(database));
        using var catalogHolder = waitForSequence ? SqlTestCatalog.Storage(database).BeginTransaction("HoldSequenceCheckpoint") : null;
        using var release = new ManualResetEventSlim();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var creating = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? blocking = null;
        Task<DatabaseResult>? dropping = null;
        Task? reserving = null;
        bool rebuiltInsideApply = false;
        SqlStatementContext statement = default;
        statement = new SqlStatementContext(transaction, coordinator, resultPreparation: new SqlResultPreparation(() =>
        {
            coordinator.TryGetStorageTransaction(transaction, out var bracket).ShouldBeTrue();
            bracket.ShouldNotBeNull().IsActive.ShouldBeTrue();
            if (busyGate)
            {
                blocking.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
                reserving.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
            }
            else if (waitForSequence)
            {
                catalogGate.IsAdmissionPaused.ShouldBeTrue();
                reserving.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
            }
            else { dropping.ShouldNotBeNull().IsCompleted.ShouldBeFalse(); }
            statement.Metrics.LiveIndexBuilds.ShouldBe(2);
            statement.References.LiveIndexes.Single().Value.ShouldHaveSingleItem().Metadata.Name.ShouldBe("ix");
            rebuiltInsideApply = true;
            return new SqlQueryResult(DatabaseResultStatus.Success, 1);
        }));
        gate.JournalSizeLimit = 2;
        try
        {
            gate.ObserveAdmissionPause().ShouldBeTrue();
            var deleting = executor.ExecuteAsync(SqlQueryRequest.FromSql("DELETE FROM items"), statement, token);
            try
            {
                // LockConstraintDeletesAsync warms the cache. Evict only while parked at admission.
                await WaitForEventAsync(events, deleting, item => item.EventId == 25 &&
                    item.Payload is { Count: 3 } payload && Equals(payload[0], database.DataStorage.Name.ToString()) &&
                    Equals(payload[1], "Statement") && Equals(payload[2], (long)transaction.Sequence.Value), token);
                statement.Metrics.LiveIndexBuilds.ShouldBe(1);
                statement.References.LiveIndexes.Single().Value.ShouldHaveSingleItem().Metadata.Name.ShouldBe("ix");
                statement.References.LiveIndexes.Clear();

                // Act. Confirm the other session is parked before allowing DELETE to enter the data gate.
                if (busyGate)
                {
                    blocking = DedicatedTestTask.Run(() =>
                    {
                        using var lease = catalogGate.Enter("HoldCatalogGate", cancellationToken: token);
                        held.SetResult();
                        release.Wait(token);
                    }, token);
                    await held.Task.WaitAsync(token);
                    SqlPlanExecutor.BeforeSequenceCreate = () => creating.TrySetResult(Thread.CurrentThread);
                    reserving = DedicatedTestTask.Run(async () =>
                    {
                        var result = await writer.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
                        result.Status.ShouldBe(DatabaseResultStatus.Success);
                    }, token);
                    await WaitForGateAsync(creating.Task, token);
                }
                else if (waitForSequence)
                {
                    var sequence = database.Catalog.Sequences.ShouldHaveSingleItem();
                    catalogGate.JournalSizeLimit = 2;
                    catalogGate.ObserveAdmissionPause().ShouldBeTrue();
                    reserving = DedicatedTestTask.Run(() => JournalAdmissionPauseTests.ReadRowsAsync(writer,
                        "SELECT CAST(nextval('s') AS INT)", 1, token), token);
                    // The guarded refusal and the retry outside the monitor each emit event 25.
                    await WaitForEventAsync(events, reserving, item => item.EventId == 25 &&
                        item.Payload is { Count: 3 } payload && Equals(payload[0], SqlTestCatalog.Storage(database).Name.ToString()) &&
                        Equals(payload[1], "SqlCatalog") && Equals(payload[2], (long)sequence.ObjectId), token, count: 2);
                }
                else
                {
                    dropping = writer.ExecuteAsync("DROP INDEX ix ON items", cancellationToken: token).AsTask();
                    await WaitForEventAsync(events, dropping, item => item.EventId == 7 &&
                        item.Payload is { Count: 4 } payload && Equals(payload[0], "db") &&
                        Equals(payload[2], FormattableString.Invariant($"Object:{table.ObjectId}")) && Equals(payload[3], "Exclusive"), token);
                }
            }
            finally
            {
                gate.JournalSizeLimit = 0;
                await deleting.WaitAsync(token);
            }

            // Assert
            rebuiltInsideApply.ShouldBeTrue();
            if (busyGate)
            {
                blocking.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
                reserving.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
            }
            else if (waitForSequence)
            {
                catalogGate.IsAdmissionPaused.ShouldBeTrue();
                reserving.ShouldNotBeNull().IsCompleted.ShouldBeFalse();
            }
            else { dropping.ShouldNotBeNull().IsCompleted.ShouldBeFalse(); }
        }
        finally
        {
            gate.JournalSizeLimit = 0;
            holder.Dispose();
            if (busyGate)
            {
                SqlPlanExecutor.BeforeSequenceCreate = null;
                release.Set();
                if (blocking is not null) { await blocking.WaitAsync(token); }
            }
            if (waitForSequence)
            {
                catalogGate.JournalSizeLimit = 0;
                catalogHolder?.Dispose();
            }
            await coordinator.RollbackAsync(transaction, token);
        }

        if (waitForSequence || busyGate)
        {
            await reserving.ShouldNotBeNull().WaitAsync(token);
            database.Catalog.GetIndexes(table.ObjectId).ShouldHaveSingleItem().Name.ShouldBe("ix");
        }
        else
        {
            (await dropping.ShouldNotBeNull().WaitAsync(token)).Status.ShouldBe(DatabaseResultStatus.Success);
            database.Catalog.GetIndexes(table.ObjectId).ShouldBeEmpty();
        }
        await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT v FROM items WHERE v=1", 1, token);
    }

    private static async Task WaitForEventAsync(TransactionEvents events, Task operation,
        Func<EventWrittenEventArgs, bool> match, CancellationToken token, int count = 1)
    {
        while (events.Events.Count(match) < count)
        {
            if (operation.IsCompleted) { await operation; break; }
            await Task.Delay(1, token);
        }

        operation.IsCompleted.ShouldBeFalse();
    }
}
