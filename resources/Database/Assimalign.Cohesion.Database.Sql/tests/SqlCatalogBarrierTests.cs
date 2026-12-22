using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises admission and live-index lookup while the two file sets have independent gates.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCatalogBarrierTests
{
    /// <summary>
    /// A failed first admission leaves no hidden identity reservation.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A paused catalog refuses heap creation before reserving an identity")]
    public async Task ExecuteAsync_CatalogPausedBeforeCreate_ShouldPreserveIdentityAndGenerationAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        var catalog = database.Catalog;
        ulong next = catalog.NextReservedIdentity;
        ulong generation = catalog.DdlGeneration;
        var gate = TransactionCheckpointInterlock.ForStorage(SqlTestCatalog.Storage(database));
        using var holder = SqlTestCatalog.Storage(database).BeginTransaction("HoldReservationCheckpoint");
        using var events = RecordAdmission();
        gate.JournalSizeLimit = 2;
        try
        {
            gate.ObserveAdmissionPause().ShouldBeTrue();

            // Act
            await AssertAdmissionRefusedAsync(writer, "CREATE TABLE other(id INT)", database, events, token);

            // Assert
            catalog.TryGetTable("dbo", "other", out _).ShouldBeFalse();
            catalog.NextReservedIdentity.ShouldBe(next);
            catalog.DdlGeneration.ShouldBe(generation);
        }
        finally { gate.JournalSizeLimit = 0; }
    }

    /// <summary>
    /// Cross the data limit twice, before another chunk and immediately before publication.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Data journal pauses allow heap creation and final index publication")]
    public async Task ExecuteAsync_IndexChunksCrossDataLimit_ShouldPublishHeapAndCompletedIndexDuringPausesAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var other = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        var rows = string.Join(',', Enumerable.Range(1, 130).Select(i => $"({i})"));
        await writer.ExecuteAsync($"INSERT INTO items VALUES {rows}", cancellationToken: token);
        database.Coordinator.Checkpoint(token);
        var data = database.DataStorage;
        var gate = TransactionCheckpointInterlock.ForStorage(data);
        using var holder = data.BeginTransaction("HoldDataCheckpoint");
        using var events = RecordAdmission();
        int committed = 0;
        bool publishedDuringPause = false;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            // The first commit stops the next chunk. The final commit leaves only publication.
            if (stage == "chunk-before-commit" && committed is 0 or 2)
            {
                gate.JournalSizeLimit = 2 * (data.JournalBytesSinceCheckpoint + 1);
                gate.ObserveAdmissionPause().ShouldBeFalse();
            }
            if (stage == "chunk-committed") { Interlocked.Increment(ref committed); }
            if (stage == "publication-before") { gate.IsAdmissionPaused.ShouldBeTrue(); }
            if (stage == "publication-after") { publishedDuringPause = gate.IsAdmissionPaused; }
        };
        var building = writer.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: token).AsTask();
        try
        {
            // Act
            await WaitForAdmissionAsync(events, database, "SqlIndexBuild", building, token);
            Volatile.Read(ref committed).ShouldBe(1);
            var heap = await other.ExecuteAsync("CREATE TABLE unrelated(id INT)", cancellationToken: token);

            // Assert
            heap.Diagnostics.ShouldBeEmpty();
            database.Catalog.TryGetTable("dbo", "unrelated", out _).ShouldBeTrue();
            gate.IsAdmissionPaused.ShouldBeTrue();
            building.IsCompleted.ShouldBeFalse();
            gate.JournalSizeLimit = 0;
            (await building.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            committed.ShouldBe(3);
            publishedDuringPause.ShouldBeTrue();
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            gate.JournalSizeLimit = 0;
            holder.Dispose();
            await building.WaitAsync(token);
        }
        var registration = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        await ReclamationWait.ReadSurvivingTreeAsync(database, registration, 130, token);
        database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
    }

    /// <summary>
    /// Inspect the abandoned owner before releasing its reader fence, then drain reclamation.
    /// </summary>
    /// <param name="sql">The DDL whose prepared owner cannot be published.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - A catalog pause at publication abandons only the prepared owner")]
    [InlineData("CREATE INDEX ix ON items(v)")]
    [InlineData("CREATE TABLE copy AS SELECT v FROM items")]
    [InlineData("ALTER TABLE items ALTER COLUMN v TYPE BIGINT")]
    public async Task ExecuteAsync_CatalogPausedAfterBuild_ShouldRefusePublicationAndReclaimOwnerAsync(string sql)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        await writer.ExecuteAsync("INSERT INTO items VALUES(1)", cancellationToken: token);
        var original = database.Catalog.CaptureSnapshot().Tables.Single();
        var gate = TransactionCheckpointInterlock.ForStorage(SqlTestCatalog.Storage(database));
        using var holder = SqlTestCatalog.Storage(database).BeginTransaction("HoldPublicationCheckpoint");
        using var events = RecordAdmission();
        ulong owner = 0;
        void Pause()
        {
            owner = database.Catalog.CaptureTableReclamations().Single().ObjectId;
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        }

        long epoch = database.TableReclamation.EnterStatement();
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) => { if (stage == "publication-before") { Pause(); } };
        SqlPlanExecutor.TableAsStage = (stage, _) => { if (stage == "BuilderCommitted") { Pause(); } };
        SqlPlanExecutor.RewriteStage = (stage, _) => { if (stage == "Prepared") { Pause(); } };
        try
        {
            // Act
            await AssertAdmissionRefusedAsync(writer, sql, database, events, token);

            // Assert while the reader still protects the abandoned pages.
            owner.ShouldBeGreaterThan(0UL);
            database.Catalog.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
            (database.DataStorage.HasOwnerPages(owner) || database.DataStorage.GetOwnerIndexPageCount(owner) > 0).ShouldBeTrue();
            database.Catalog.CaptureSnapshot().Tables.Single().ObjectId.ShouldBe(original.ObjectId);
            database.Catalog.GetIndexes(original.ObjectId).ShouldBeEmpty();
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            database.IndexManager.TryGetIndex(original.ObjectId, "ix", out _).ShouldBeFalse();
        }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            SqlPlanExecutor.TableAsStage = null;
            SqlPlanExecutor.RewriteStage = null;
            gate.JournalSizeLimit = 0;
            holder.Dispose();
            database.TableReclamation.ExitStatement(epoch);
        }
        await ReclamationWait.DrainReclamationAsync(database, token);
        database.DataStorage.HasOwnerPages(owner).ShouldBeFalse();
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT v FROM items", 1, token);
    }

    /// <summary>
    /// Verify rollback of a staged change when its final catalog admission fails.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A catalog pause at COMMIT discards the staged function replacement")]
    public async Task ExecuteAsync_CatalogPausedAtCommit_ShouldKeepOriginalFunctionAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1", cancellationToken: token);
        ulong generation = database.Catalog.DdlGeneration;
        await writer.ExecuteAsync("BEGIN", cancellationToken: token);
        await writer.ExecuteAsync("CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2", cancellationToken: token);
        await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT advance(0) - 1", 1, token);
        var gate = TransactionCheckpointInterlock.ForStorage(SqlTestCatalog.Storage(database));
        using var holder = SqlTestCatalog.Storage(database).BeginTransaction("HoldFunctionCheckpoint");
        using var events = RecordAdmission();
        gate.JournalSizeLimit = 2;
        try
        {
            gate.ObserveAdmissionPause().ShouldBeTrue();
            // Act
            await AssertAdmissionRefusedAsync(writer, "COMMIT", database, events, token);

            // Assert
            writer.CurrentTransaction.ShouldBeNull();
            database.Catalog.DdlGeneration.ShouldBe(generation);
            await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT advance(0)", 1, token);
        }
        finally { gate.JournalSizeLimit = 0; }
    }

    /// <summary>
    /// Evict the entry during admission and verify its reconstruction inside the active bracket.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - DELETE resolves a cold live-index entry inside coordinated apply")]
    public async Task ExecuteAsync_LiveIndexEvictedBeforeApply_ShouldRebuildUnderWriteGateAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        await session.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO items VALUES(1)", cancellationToken: token);
        var executor = new SqlQueryExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        var coordinator = database.Coordinator;
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var gate = TransactionCheckpointInterlock.ForStorage(database.DataStorage);
        using var holder = database.DataStorage.BeginTransaction("HoldDeleteCheckpoint");
        using var events = RecordAdmission();
        bool rebuiltInsideApply = false;
        SqlStatementContext statement = default;
        statement = new SqlStatementContext(transaction, coordinator, resultPreparation: new SqlResultPreparation(() =>
        {
            coordinator.TryGetStorageTransaction(transaction, out var bracket).ShouldBeTrue();
            bracket.ShouldNotBeNull().IsActive.ShouldBeTrue();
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
                // Act. LockConstraintDeletesAsync warms the cache. Evict that entry only
                // while the DELETE is parked at admission, before it opens its bracket.
                await WaitForAdmissionAsync(events, database, "Statement", deleting, token);
                statement.Metrics.LiveIndexBuilds.ShouldBe(1);
                statement.References.LiveIndexes.Single().Value.ShouldHaveSingleItem().Metadata.Name.ShouldBe("ix");
                statement.References.LiveIndexes.Clear();
            }
            finally
            {
                gate.JournalSizeLimit = 0;
                await deleting.WaitAsync(token);
            }

            // Assert
            rebuiltInsideApply.ShouldBeTrue();
        }
        finally
        {
            gate.JournalSizeLimit = 0;
            holder.Dispose();
            await coordinator.RollbackAsync(transaction, token);
        }
        await JournalAdmissionPauseTests.ReadRowsAsync(session, "SELECT v FROM items WHERE v=1", 1, token);
    }

    private static SqlDatabaseEngine CreateEngine() => SqlDatabaseEngine.Create("catalog-barriers", new()
    {
        CheckpointJournalSize = 0,
        CheckpointInterval = TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1)
    });

    private static EventSourceRecorder RecordAdmission() => new(
        EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Transactions"), EventLevel.Verbose);

    private static async Task WaitForAdmissionAsync(EventSourceRecorder events, SqlDatabase database, string bracket,
        Task operation, CancellationToken token)
    {
        while (!events.Events.Any(item => item.EventId == 25 && Equals(item.Payload![0], database.DataStorage.Name.ToString()) &&
            Equals(item.Payload[1], bracket)))
        {
            if (operation.IsCompleted) { await operation; break; }
            await Task.Delay(1, token);
        }
        operation.IsCompleted.ShouldBeFalse("The operation must still be waiting for admission.");
        TransactionCheckpointInterlock.ForStorage(database.DataStorage).IsAdmissionPaused.ShouldBeTrue();
    }

    private static async Task AssertAdmissionRefusedAsync(SqlDatabaseSession writer, string sql, SqlDatabase database,
        EventSourceRecorder events, CancellationToken token)
    {
        var failure = await Should.ThrowAsync<SqlTimeoutException>(() => writer.ExecuteAsync(sql, cancellationToken: token).AsTask());
        failure.Diagnostics.ShouldContain(item => item.Code == "CK04014");
        token.IsCancellationRequested.ShouldBeFalse();
        TransactionCheckpointInterlock.ForStorage(SqlTestCatalog.Storage(database)).IsAdmissionPaused.ShouldBeTrue();
        // Guarded admission logs the refusal itself. A subsequent retry wait would emit another event.
        events.Events.Count(item => item.EventId == 25 && Equals(item.Payload![0], SqlTestCatalog.Storage(database).Name.ToString())).ShouldBe(1);
        database.IsOffline.ShouldBeFalse();
    }
}
