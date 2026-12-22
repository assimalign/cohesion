using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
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

    private static async Task ExerciseBindingAsync(bool waitForSequence, CancellationToken token)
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
        var catalogGate = TransactionCheckpointInterlock.ForStorage(database.CatalogStorage);
        using var catalogHolder = waitForSequence ? database.CatalogStorage.BeginTransaction("HoldSequenceCheckpoint") : null;
        Task<DatabaseResult>? dropping = null;
        Task? reserving = null;
        bool rebuiltInsideApply = false;
        SqlStatementContext statement = default;
        statement = new SqlStatementContext(transaction, coordinator, resultPreparation: new SqlResultPreparation(() =>
        {
            coordinator.TryGetStorageTransaction(transaction, out var bracket).ShouldBeTrue();
            bracket.ShouldNotBeNull().IsActive.ShouldBeTrue();
            if (waitForSequence)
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
                if (waitForSequence)
                {
                    var sequence = database.Catalog.Sequences.ShouldHaveSingleItem();
                    catalogGate.JournalSizeLimit = 2;
                    catalogGate.ObserveAdmissionPause().ShouldBeTrue();
                    reserving = DedicatedTestTask.Run(() => JournalAdmissionPauseTests.ReadRowsAsync(writer,
                        "SELECT CAST(nextval('s') AS INT)", 1, token), token);
                    // The guarded refusal and the retry outside the monitor each emit event 25.
                    await WaitForEventAsync(events, reserving, item => item.EventId == 25 &&
                        item.Payload is { Count: 3 } payload && Equals(payload[0], database.CatalogStorage.Name.ToString()) &&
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
            if (waitForSequence)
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
            if (waitForSequence)
            {
                catalogGate.JournalSizeLimit = 0;
                catalogHolder?.Dispose();
            }
            await coordinator.RollbackAsync(transaction, token);
        }

        if (waitForSequence)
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
