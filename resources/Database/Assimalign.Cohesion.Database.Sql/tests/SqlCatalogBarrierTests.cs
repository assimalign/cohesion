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
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises admission and live-index lookup on the database write gate.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCatalogBarrierTests
{
    /// <summary>
    /// Waiting for initial admission leaves no hidden identity reservation.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - A paused catalog delays heap creation before reserving an identity")]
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
            var creating = writer.ExecuteAsync("CREATE TABLE other(id INT)", cancellationToken: token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, creating, token);

            // Assert
            catalog.TryGetTable("dbo", "other", out _).ShouldBeFalse();
            catalog.NextReservedIdentity.ShouldBe(next);
            catalog.DdlGeneration.ShouldBe(generation);
            Resume(gate, holder, token);
            (await creating.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            catalog.TryGetTable("dbo", "other", out _).ShouldBeTrue();
        }
        finally { gate.JournalSizeLimit = 0; }
    }

    /// <summary>
    /// Cross the data limit twice, before another chunk and immediately before publication.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Heap creation and final index publication wait for the journal pause")]
    public async Task ExecuteAsync_IndexChunksCrossDataLimit_ShouldPublishHeapAndCompletedIndexAfterPausesAsync()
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
        long table = (long)database.Catalog.Tables.ShouldHaveSingleItem().ObjectId;
        int committed = 0;
        bool? publishedDuringPause = null;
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
            await WaitForAdmissionAsync(events, database, "Statement", building, token);
            Volatile.Read(ref committed).ShouldBe(1);
            var heap = other.ExecuteAsync("CREATE TABLE unrelated(id INT)", cancellationToken: token).AsTask();
            await WaitForAdmissionAsync(events, database, "SqlCatalog", heap, token);

            // Assert: neither writer can pass the first pause. The last chunk crosses
            // the limit again, leaving the completed tree waiting for publication.
            database.Catalog.TryGetTable("dbo", "unrelated", out _).ShouldBeFalse();
            gate.IsAdmissionPaused.ShouldBeTrue();
            building.IsCompleted.ShouldBeFalse();
            gate.JournalSizeLimit = 0;
            while (!events.Events.Any(item => item.EventId == 25 && Equals(item.Payload![0], data.Name.ToString()) &&
                Equals(item.Payload[1], "SqlCatalog") && Equals(item.Payload[2], table)))
            {
                if (building.IsCompleted) { await building; break; }
                await Task.Delay(1, token);
            }
            Volatile.Read(ref committed).ShouldBe(3);
            gate.IsAdmissionPaused.ShouldBeTrue();
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            building.IsCompleted.ShouldBeFalse();
            gate.JournalSizeLimit = 0;
            (await building.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            (await heap.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            database.Catalog.TryGetTable("dbo", "unrelated", out _).ShouldBeTrue();
            committed.ShouldBe(3);
            publishedDuringPause.ShouldBe(false);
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
    /// <param name="deadline">Whether the statement deadline ends the wait.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Cancelling publication during a catalog pause abandons only the prepared owner")]
    [InlineData("CREATE INDEX ix ON items(v)", false)]
    [InlineData("CREATE INDEX ix ON items(v)", true)]
    [InlineData("CREATE TABLE copy AS SELECT v FROM items", false)]
    [InlineData("CREATE TABLE copy AS SELECT v FROM items", true)]
    [InlineData("ALTER TABLE items ALTER COLUMN v TYPE BIGINT", false)]
    [InlineData("ALTER TABLE items ALTER COLUMN v TYPE BIGINT", true)]
    [InlineData("ALTER TABLE items ADD COLUMN n INT GENERATED ALWAYS AS (v+1) STORED", false)]
    [InlineData("ALTER TABLE items ADD COLUMN n INT GENERATED ALWAYS AS (v+1) STORED", true)]
    [InlineData("CREATE TABLE keyed(id INT PRIMARY KEY)", false)]
    [InlineData("CREATE TABLE keyed(id INT PRIMARY KEY)", true)]
    public async Task ExecuteAsync_CatalogPausedAfterBuild_ShouldCancelPublicationAndReclaimOwnerAsync(string sql, bool deadline)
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
        var beforePublication = sql.StartsWith("CREATE TABLE keyed", StringComparison.Ordinal) ? "root-committed" : "publication-before";
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) => { if (stage == beforePublication) { Pause(); } };
        SqlPlanExecutor.TableAsStage = (stage, _) => { if (stage == "BuilderCommitted") { Pause(); } };
        SqlPlanExecutor.RewriteStage = (stage, _) => { if (stage == "Prepared") { Pause(); } };
        try
        {
            // Act
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            writer.StatementTimeout = TimeSpan.FromHours(1);
            var publication = writer.ExecuteAsync(sql, cancellationToken: caller.Token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, publication, token);
            await InterruptPublicationAsync(writer, deadline, caller, publication, token);
            token.IsCancellationRequested.ShouldBeFalse();

            // Assert while the reader still protects the abandoned pages.
            owner.ShouldBeGreaterThan(0UL);
            database.Catalog.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
            (database.DataStorage.GetOwnerPageCount(owner) != 0 || database.DataStorage.GetOwnerIndexPageCount(owner) > 0).ShouldBeTrue();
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
        await ReclamationWait.WaitDoneAsync(database, [owner], token);
        database.DataStorage.GetOwnerPageCount(owner).ShouldBe(0);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT v FROM items", 1, token);
    }

    /// <summary>
    /// An interrupted TRUNCATE wait leaves the source intact and reclaims both replacement owners.
    /// </summary>
    /// <param name="deadline">Whether the statement deadline ends the wait.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Interrupting TRUNCATE publication detaches and reclaims its replacements")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_TruncatePausedAfterPreparation_ShouldReclaimReplacementAsync(bool deadline)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT PRIMARY KEY)", cancellationToken: token);
        await writer.ExecuteAsync("INSERT INTO items VALUES(1)", cancellationToken: token);
        var original = database.IndexManager.ExportRegistrations();
        var storage = SqlTestCatalog.Storage(database);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var holder = storage.BeginTransaction("HoldTruncatePublicationCheckpoint");
        using var events = RecordAdmission();
        ulong[] owners = [];
        SqlPlanExecutor.TruncatePrepared = () =>
        {
            owners = database.Catalog.CaptureTableReclamations().Select(item => item.ObjectId).ToArray();
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        };
        long epoch = database.TableReclamation.EnterStatement();
        try
        {
            // Act
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            writer.StatementTimeout = TimeSpan.FromHours(1);
            var truncate = writer.ExecuteAsync("TRUNCATE TABLE items", cancellationToken: caller.Token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, truncate, token);
            await InterruptPublicationAsync(writer, deadline, caller, truncate, token);

            // Assert
            owners.Length.ShouldBe(2);
            database.IndexManager.ExportRegistrations().ShouldBe(original);
            database.Catalog.GetPendingTableReclamations().ShouldBe(owners, ignoreOrder: true);
            foreach (ulong owner in owners) { database.Catalog.IsOwnerPrepared(owner).ShouldBeFalse(); }
        }
        finally
        {
            SqlPlanExecutor.TruncatePrepared = null;
            gate.JournalSizeLimit = 0;
            holder.Dispose();
            database.TableReclamation.ExitStatement(epoch);
        }
        await ReclamationWait.DrainReclamationAsync(database, token);
        await ReclamationWait.WaitDoneAsync(database, owners, token);
        await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT v FROM items WHERE v=1", 1, token);
    }

    private static async Task InterruptPublicationAsync(SqlDatabaseSession writer, bool deadline,
        CancellationTokenSource caller, Task operation, CancellationToken token)
    {
        if (deadline)
        {
            writer.ExpireStatementTimerForTest();
            var failure = await Should.ThrowAsync<SqlTimeoutException>(() => operation.WaitAsync(token));
            failure.Diagnostics.ShouldContain(item => item.Code == "CK04014");
            failure.SqlState.ShouldBe("57014");
        }
        else
        {
            caller.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => operation.WaitAsync(token));
        }
        token.ThrowIfCancellationRequested();
        writer.StatementTimeout = TimeSpan.Zero;
    }

    /// <summary>
    /// Cancel the admission wait before validation and explicitly roll the staged change back.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Cancelling a paused COMMIT leaves the staged function available for rollback")]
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
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var committing = writer.ExecuteAsync("COMMIT", cancellationToken: caller.Token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, committing, token);
            caller.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => committing.WaitAsync(token));

            // Assert
            writer.CurrentTransaction.ShouldNotBeNull();
            (await writer.ExecuteAsync("ROLLBACK", cancellationToken: token)).Diagnostics.ShouldBeEmpty();
            writer.CurrentTransaction.ShouldBeNull();
            database.Catalog.DdlGeneration.ShouldBe(generation);
            await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT advance(0)", 1, token);
        }
        finally { gate.JournalSizeLimit = 0; }
    }

    /// <summary>
    /// Hold the checkpoint after the tree is complete. Only publication may repeat.
    /// </summary>
    /// <param name="createTable">Whether the tree belongs to a new primary key.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - A checkpoint before table or index publication keeps the completed tree")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_CatalogPausedBeforeTreePublication_ShouldPublishOnceAsync(bool createTable)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE items(v INT)", cancellationToken: token);
        await writer.ExecuteAsync("INSERT INTO items VALUES (1),(2)", cancellationToken: token);
        var storage = SqlTestCatalog.Storage(database);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var holder = storage.BeginTransaction("HoldTreePublicationCheckpoint");
        using var events = RecordAdmission();
        int roots = 0, copied = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, rows, _) =>
        {
            if (stage == "root-committed") { roots++; }
            if (stage == "chunk-committed") { copied += rows; }
            if (stage != (createTable ? "root-committed" : "publication-before")) { return; }
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        };
        try
        {
            // Act
            var creating = writer.ExecuteAsync(createTable ? "CREATE TABLE keyed(id INT PRIMARY KEY)" :
                "CREATE INDEX ix ON items(v)", cancellationToken: token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, creating, token);
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            database.Catalog.TryGetTable("dbo", "keyed", out _).ShouldBeFalse();
            Resume(gate, holder, token);
            (await creating.WaitAsync(token)).Diagnostics.ShouldBeEmpty();

            // Assert
            roots.ShouldBe(1);
            copied.ShouldBe(createTable ? 0 : 2);
            database.Catalog.TryGetTable("dbo", "keyed", out _).ShouldBe(createTable);
            var registration = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
            if (!createTable) { await ReclamationWait.ReadSurvivingTreeAsync(database, registration, 2, token); }
            database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; gate.JournalSizeLimit = 0; }
    }

    /// <summary>
    /// A pause after the definition lease is granted keeps competing metadata waiting until
    /// publication, and the waiting statements then run against the published catalog.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Definition lease keeps other metadata waiting while a catalog write waits")]
    public async Task ExecuteAsync_DefinitionPausedAfterLease_ShouldKeepMetadataWaitingAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await using var schemaSession = await database.CreateSessionAsync(token);
        await using var tableSession = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE TABLE seed(id INT)", cancellationToken: token);
        var storage = SqlTestCatalog.Storage(database);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var holder = storage.BeginTransaction("HoldDefinitionCheckpoint");
        using var events = RecordAdmission();
        int paused = 0;
        SqlDdlInterlock.DefinitionLeaseGranted = (locks, mode) =>
        {
            if (ReferenceEquals(locks, database.Coordinator.LockManager) && mode == LockMode.Exclusive &&
                Interlocked.Exchange(ref paused, 1) == 0)
            {
                gate.JournalSizeLimit = 2;
                gate.ObserveAdmissionPause().ShouldBeTrue();
            }
        };
        int Waits() => events.Events.Count(item => item.EventId == 25 && Equals(item.Payload![0], storage.Name.ToString()));
        try
        {
            // Act: the other statements wait for admission, ahead of the definition lease.
            var creating = writer.ExecuteAsync("CREATE VIEW v AS SELECT id FROM seed", cancellationToken: token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, creating, token);
            var schema = schemaSession.ExecuteAsync("CREATE SCHEMA waiting", cancellationToken: token).AsTask();
            while (Waits() < 2) { schema.IsCompleted.ShouldBeFalse(); await Task.Delay(1, token); }
            var table = tableSession.ExecuteAsync("CREATE TABLE waiting(id INT)", cancellationToken: token).AsTask();
            while (Waits() < 3) { table.IsCompleted.ShouldBeFalse(); await Task.Delay(1, token); }

            // Assert
            creating.IsCompleted.ShouldBeFalse();
            schema.IsCompleted.ShouldBeFalse();
            table.IsCompleted.ShouldBeFalse();
            Resume(gate, holder, token);
            (await creating.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            (await schema.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            (await table.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            var snapshot = database.Catalog.CaptureSnapshot();
            snapshot.Views.ShouldHaveSingleItem().Name.ShouldBe("v");
            snapshot.Tables.Select(created => created.Name).ShouldContain("waiting");
        }
        finally
        {
            SqlDdlInterlock.DefinitionLeaseGranted = null;
            gate.JournalSizeLimit = 0;
        }
    }

    /// <summary>
    /// The wait after validation belongs to the commit itself and survives caller cancellation.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - COMMIT waits out a checkpoint after the staged function is validated")]
    public async Task ExecuteAsync_CatalogPausedAfterFunctionValidation_ShouldFinishCommitAsync()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var writer = await database.CreateSessionAsync(token);
        await writer.ExecuteAsync("CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1", cancellationToken: token);
        ulong generation = database.Catalog.DdlGeneration;
        await writer.ExecuteAsync("BEGIN", cancellationToken: token);
        await writer.ExecuteAsync("CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2", cancellationToken: token);
        var context = writer.CurrentTransaction.ShouldNotBeNull().Context;
        var validate = context.BeforeCommit.ShouldNotBeNull();
        var storage = SqlTestCatalog.Storage(database);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var holder = storage.BeginTransaction("HoldValidatedFunctionCheckpoint");
        using var events = RecordAdmission();
        context.BeforeCommit = async cancellationToken =>
        {
            // COMMIT identifies the staged replacement by the callback's target.
            context.BeforeCommit = validate;
            await validate(cancellationToken);
            gate.JournalSizeLimit = 2;
            gate.ObserveAdmissionPause().ShouldBeTrue();
        };
        try
        {
            // Act
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(token);
            var committing = writer.ExecuteAsync("COMMIT", cancellationToken: caller.Token).AsTask();
            await WaitForCatalogAdmissionAsync(events, database, committing, token);
            caller.Cancel();
            database.Catalog.DdlGeneration.ShouldBe(generation);
            Resume(gate, holder, token);

            // Assert
            (await committing.WaitAsync(token)).Diagnostics.ShouldBeEmpty();
            writer.CurrentTransaction.ShouldBeNull();
            database.Catalog.DdlGeneration.ShouldBe(generation + 1);
            await JournalAdmissionPauseTests.ReadRowsAsync(writer, "SELECT advance(0) - 1", 1, token);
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

    private static async Task WaitForCatalogAdmissionAsync(EventSourceRecorder events, SqlDatabase database,
        Task operation, CancellationToken token)
    {
        var storage = SqlTestCatalog.Storage(database);
        int WaitCount() => events.Events.Count(item => item.EventId == 25 && Equals(item.Payload![0], storage.Name.ToString()));
        while (WaitCount() == 0 && !operation.IsCompleted) { await Task.Delay(1, token); }
        if (operation.IsCompleted) { await operation; }
        operation.IsCompleted.ShouldBeFalse();
        WaitCount().ShouldBe(1);
        TransactionCheckpointInterlock.ForStorage(storage).IsAdmissionPaused.ShouldBeTrue();
        database.IsOffline.ShouldBeFalse();
    }

    private static void Resume(TransactionCheckpointInterlock gate, StorageTransaction holder, CancellationToken token)
    {
        gate.JournalSizeLimit = long.MaxValue;
        holder.Rollback();
        gate.TryCheckpoint(TimeSpan.FromSeconds(10), token).ShouldBeTrue();
    }
}
