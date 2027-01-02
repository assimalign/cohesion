using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Storage operations of the SQL engine: a failed journal fsync takes the database offline until
/// it is reopened (#1243), the buffer pool and the checkpoint triggers are options (#1254), and a
/// deferred undo is retried on its own backoff (#1226).
/// </summary>
[Collection(nameof(SqlWorkerResilienceTests))]
public sealed class SqlStorageOperationsTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The commit's journal fsync fails: the caller gets the unconfirmed commit, and from then on
    /// every operation — a new session, a statement, BEGIN, COMMIT and ROLLBACK of an open
    /// transaction, over the wire too — is refused with CS04004, and nothing reaches the files, while the background workers run and when the sessions close. Reopening the database
    /// runs recovery, which keeps the commit when its record's bytes survived and drops it when
    /// they were lost with the failed fsync; the open transaction is aborted either way.
    /// </summary>
    /// <param name="recordSurvives">False to reopen with only the journal bytes a durable flush confirmed.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Offline: a failed journal fsync refuses every operation until the reopen, whose recovery decides")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commit_JournalFsyncFails_ShouldRefuseEveryOperationUntilReopened(bool recordSurvives)
    {
        // Arrange: quiet workers, so none of them makes the commit record durable before the
        // committer's own fsync; the test runs their passes itself after the failure.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true) { LoseUnconfirmedJournalOnReopen = !recordSurvives };
        await using var harness = await ServerTestHarness.StartAsync(configureEngine: options =>
        {
            options.StorageStrategy = strategy;
            options.CheckpointInterval = TimeSpan.FromHours(1);
            options.PageWriteBackInterval = TimeSpan.FromHours(1);
            options.MaintenanceInterval = TimeSpan.FromHours(1);
        });
        const string name = ServerTestHarness.DatabaseName;
        var database = await harness.Engine.OpenDatabaseAsync(name);
        await using var wire = await harness.DialAsync();
        await wire.HandshakeAsync();
        var session = await database.CreateSessionAsync();
        var other = await database.CreateSessionAsync();
        var open = await other.BeginTransactionAsync();
        await other.ExecuteAsync("INSERT INTO users (id, name) VALUES (30, 'open')");

        // Act: the commit record is appended and its fsync fails.
        DatabaseTransactionCommitUnconfirmedException unconfirmed;
        using (var failures = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1))
        {
            unconfirmed = await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                await session.ExecuteAsync("INSERT INTO users (id, name) VALUES (20, 'unconfirmed')"));
            failures.Remaining.ShouldBe(0);
        }

        var dataAtTheFailure = strategy.Capture(name);

        // Inspect the storage flag before any session operation, then force a worker pass.
        bool offlineAtOnce = database.DataStorage.IsOffline;
        database.DataStorage.CheckpointJournalSize = 1;
        foreach (var worker in harness.Engine.Workers.OfType<DatabaseEngineWorker>())
        {
            worker.RunIteration(CancellationToken.None).ShouldBeTrue(worker.Fault?.ToString());
        }

        var dataAfterTheWorkers = strategy.Capture(name);
        var refusals = new List<DatabaseOfflineException>
        {
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await database.CreateSessionAsync()),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await session.ExecuteAsync("SELECT id FROM users")),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await session.BeginTransactionAsync()),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await other.ExecuteAsync("SELECT id FROM users")),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await open.CommitAsync()),
            await Should.ThrowAsync<DatabaseOfflineException>(async () => await open.RollbackAsync()),
        };

        // Over the wire: a statement on a session opened before the failure, and a new session.
        await wire.SendAsync((ProtocolMessageType)SqlProtocolMessageType.Execute, ProtocolExecuteMessage.Create("SELECT id FROM users").Encode());
        var statementError = ProtocolErrorMessage.Decode((await wire.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);
        await using var late = await harness.DialAsync();
        await late.SendAsync(ProtocolMessageType.Startup, new ProtocolStartupMessage(ProtocolVersion.Current, name, "late").Encode());
        await late.ExpectAsync(ProtocolMessageType.Authenticate);
        await late.SendAsync(ProtocolMessageType.AuthenticateResponse);
        var handshakeError = ProtocolErrorMessage.Decode((await late.ExpectAsync(ProtocolMessageType.Error)).Payload.Span);

        // Then the sessions close.
        await other.DisposeAsync();
        await session.DisposeAsync();
        bool offlineAfterTheClose = database.IsOffline;
        var dataBeforeTheReopen = strategy.Capture(name);

        var reopened = await harness.Engine.OpenDatabaseAsync(name);
        await using var observer = await reopened.CreateSessionAsync();
        var ids = await Ids(observer);

        // A handle of the closed instance still gets the coded refusal, not the state its close
        // left the transaction in.
        var staleCommit = await Should.ThrowAsync<DatabaseOfflineException>(async () => await open.CommitAsync());

        // Assert: the coded refusals, everywhere.
        unconfirmed.InnerException.ShouldBeOfType<TransactionCommitUnconfirmedException>();
        unconfirmed.Diagnostics.ShouldContain(d => d.Code == "CS04004");
        unconfirmed.Message.ShouldStartWith("Database 'app' went offline while a transaction was committing", Case.Sensitive);
        StorageOfflineException.Find(unconfirmed).ShouldNotBeNull();
        refusals.ShouldAllBe(refusal => refusal.Diagnostics.Count == 1 && refusal.Diagnostics[0].Code == "CS04004" && refusal.Message.StartsWith("Database", StringComparison.Ordinal));
        statementError.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        wire.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        statementError.Message.ShouldStartWith("Database", Case.Sensitive);
        handshakeError.Code.ShouldBe(ProtocolErrorCode.Unavailable);
        late.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        handshakeError.Message.ShouldStartWith("Database", Case.Sensitive);
        harness.Engine.State.ShouldBe(EngineState.Running);

        staleCommit.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");

        // Assert: nothing reached the files after the failure, from the workers or the close.
        offlineAtOnce.ShouldBeTrue();
        dataAfterTheWorkers.Data.ShouldBe(dataAtTheFailure.Data);
        dataAfterTheWorkers.Journal.ShouldBe(dataAtTheFailure.Journal);
        offlineAfterTheClose.ShouldBeTrue();
        dataBeforeTheReopen.Data.ShouldBe(dataAtTheFailure.Data);
        dataBeforeTheReopen.Journal.ShouldBe(dataAtTheFailure.Journal);

        // Assert: the reopen is a new, online instance, and recovery decided.
        reopened.ShouldNotBeSameAs(database);
        reopened.IsOffline.ShouldBeFalse();
        ids.ShouldBe(recordSurvives ? [1L, 2L, 20L] : [1L, 2L]);
    }

    /// <summary>
    /// A failed flush stops writes immediately. Dirty catalog pages on another database
    /// on the same engine prove that the worker pass would have written those pages.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Offline: a failed fsync stops writes before the next engine call")]
    public async Task Commit_JournalFsyncFails_ShouldStopWriteBackAtOnce()
    {
        // Arrange: quiet workers, so only the passes the test runs write anything back.
        const string name = "data-fails";
        const string control = "control";
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", QuietOptions(strategy));
        var database = await engine.CreateDatabaseAsync(name);
        var controlDatabase = await engine.CreateDatabaseAsync(control);
        await using var session = await database.CreateSessionAsync();
        await using var controlSession = await controlDatabase.CreateSessionAsync();
        foreach (var target in new[] { session, controlSession })
        {
            await target.ExecuteAsync("CREATE TABLE t1 (id INT NOT NULL, val INT)");
            await target.ExecuteAsync("CREATE TABLE t2 (id INT NOT NULL, val INT)");
            await target.ExecuteAsync("CREATE INDEX ix_t1_val ON t1 (val)");
        }

        // Act: the journal's fsync fails on the commit.
        int unspent;
        using (var failures = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1, databaseName: name))
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                await session.ExecuteAsync("INSERT INTO t1 (id, val) VALUES (1, 1)"));
            unspent = failures.Remaining;
        }

        bool offlineAtOnce = database.DataStorage.IsOffline;
        var atTheFailure = strategy.Capture(name);
        var controlBefore = strategy.Capture(control);
        database.DataStorage.CheckpointJournalSize = 1;
        foreach (var worker in engine.Workers.OfType<DatabaseEngineWorker>())
        {
            worker.RunIteration(CancellationToken.None).ShouldBeTrue(worker.Fault?.ToString());
        }

        var afterTheWorkers = strategy.Capture(name);
        var controlAfter = strategy.Capture(control);

        // Assert
        unspent.ShouldBe(0);
        offlineAtOnce.ShouldBeTrue();
        afterTheWorkers.Data.ShouldBe(atTheFailure.Data);
        afterTheWorkers.Journal.ShouldBe(atTheFailure.Journal);
        controlAfter.Data.ShouldNotBe(controlBefore.Data);
        controlDatabase.IsOffline.ShouldBeFalse();
    }

    /// <summary>
    /// A failed DDL commit fences the database before the next engine call. The workers
    /// cannot write, and a transaction that wrote before the failure cannot commit.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Offline: a failed DDL flush stops writes and refuses a pending commit")]
    public async Task Ddl_JournalFsyncFails_ShouldRefusePendingCommit()
    {
        // Arrange: dirty data pages, and a transaction with a pending write.
        const string name = "catalog-fails";
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", QuietOptions(strategy));
        var database = await engine.CreateDatabaseAsync(name);
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 1), (2, 2), (3, 3)");
        var pending = await other.BeginTransactionAsync();
        await other.ExecuteAsync("INSERT INTO t (id, val) VALUES (4, 4)");

        // Act: the journal's fsync fails while CREATE TABLE commits its catalog bracket.
        DatabaseTransactionCommitUnconfirmedException ddl;
        int unspent;
        using (var failures = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1, databaseName: name))
        {
            ddl = await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                await session.ExecuteAsync("CREATE TABLE u (id INT NOT NULL)"));
            unspent = failures.Remaining;
        }

        bool dataOfflineAtOnce = database.DataStorage.IsOffline;
        var dataAtTheFailure = strategy.Capture(name);
        database.DataStorage.CheckpointJournalSize = 1;
        foreach (var worker in engine.Workers.OfType<DatabaseEngineWorker>())
        {
            worker.RunIteration(CancellationToken.None).ShouldBeTrue(worker.Fault?.ToString());
        }

        var dataAfterTheWorkers = strategy.Capture(name);
        var commit = await Should.ThrowAsync<DatabaseOfflineException>(async () => await pending.CommitAsync());

        // Assert
        unspent.ShouldBe(0);
        ddl.Diagnostics.ShouldContain(d => d.Code == "CS04004");
        ddl.Message.ShouldStartWith("Database", Case.Sensitive);
        StorageOfflineException.Find(ddl).ShouldNotBeNull().CommitRecordWritten.ShouldBeTrue();
        dataOfflineAtOnce.ShouldBeTrue();
        dataAfterTheWorkers.Data.ShouldBe(dataAtTheFailure.Data);
        dataAfterTheWorkers.Journal.ShouldBe(dataAtTheFailure.Journal);
        commit.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        engine.OfflineDatabases.ShouldBe([(DatabaseName)name]);
    }

    /// <summary>
    /// A DDL statement can cross several durability boundaries. Each
    /// of its journal fsyncs fails in turn, with the record bytes surviving, and the database is
    /// reopened. Whatever part of the statement the reopen keeps, the caller was told the outcome
    /// is unconfirmed, never that the statement was refused: a caller told "refused" would not
    /// look for the effect, and here it can survive (#1243, the CREATE TABLE, CREATE INDEX,
    /// DROP TABLE and ALTER TABLE cases of probe P2c).
    /// </summary>
    /// <param name="ddl">The statement.</param>
    /// <param name="count">A count query over the system views that reads the statement's effect.</param>
    /// <param name="countWhenApplied">The count when the statement's effect survived the reopen.</param>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Offline: a DDL statement whose fsync fails is unconfirmed, whichever bracket failed")]
    [InlineData("CREATE TABLE t2 (id INT NOT NULL)", "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 't2'", 1L)]
    [InlineData("CREATE INDEX ix_name ON t (name)", "SELECT COUNT(*) FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME = 'ix_name'", 1L)]
    [InlineData("DROP TABLE t", "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 't'", 0L)]
    [InlineData("ALTER TABLE t ADD COLUMN extra INT", "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE COLUMN_NAME = 'extra'", 1L)]
    [InlineData("TRUNCATE TABLE t", "SELECT COUNT(*) FROM t", 0L)]
    [InlineData("ALTER TABLE t ALTER COLUMN id TYPE BIGINT", "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE COLUMN_NAME = 'id' AND UPPER(DATA_TYPE) = 'BIGINT'", 1L)]
    [InlineData("CREATE INDEX words ON t USING FULLTEXT(name)", "SELECT COUNT(*) FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME = 'words'", 1L)]
    [InlineData("CREATE INDEX places ON t USING SPATIAL(g) WITH (xmin=0,ymin=0,xmax=10,ymax=10)", "SELECT COUNT(*) FROM COHESION_SCHEMA.INDEXES WHERE INDEX_NAME = 'places'", 1L)]
    public async Task Ddl_EveryFsyncFails_ShouldBeUnconfirmed(string ddl, string count, long countWhenApplied)
    {
        var outcomes = new List<bool>();
        for (int skip = 0; skip < 16; skip++)
        {
            // Arrange: a fresh database for each fsync to fail.
            const string name = "ddl";
            var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
            await using var engine = SqlDatabaseEngine.Create("sql-engine", QuietOptions(strategy));
            var database = await engine.CreateDatabaseAsync(name);
            await using (var setup = await database.CreateSessionAsync())
            {
                await setup.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, name VARCHAR(50), g GEOMETRY(GEOMETRY,0))");
                await setup.ExecuteAsync("INSERT INTO t VALUES (1, 'a', 'POINT(1 1)'), (2, 'b', 'POINT(2 2)')");
            }

            // Act: fail the statement's fsync after letting `skip` through.
            Exception? error;
            int unspent;
            await using (var session = await database.CreateSessionAsync())
            {
                using var failures = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1, skip);
                error = await Record.ExceptionAsync(async () => await session.ExecuteAsync(ddl));
                unspent = failures.Remaining;
            }

            if (unspent == 1)
            {
                // The statement made fewer fsyncs than `skip`: every one of them has failed once.
                error.ShouldBeNull();
                break;
            }

            var reopened = await engine.OpenDatabaseAsync(name);
            await using var observer = await reopened.CreateSessionAsync();
            outcomes.Add(await Scalar(observer, count) == countWhenApplied);

            // Assert: the caller learned the outcome is unknown, whichever fsync failed: a bracket
            // the statement committed by itself, or its transaction's commit record.
            StorageOfflineException.Find(error.ShouldBeOfType<DatabaseTransactionCommitUnconfirmedException>($"fsync {skip + 1} of '{ddl}'"))
                .ShouldNotBeNull();
        }

        // Assert: the statement made several fsyncs, and in at least one case its effect survived,
        // the case a refusal would misreport.
        outcomes.Count.ShouldBeGreaterThan(0);
        outcomes.ShouldContain(true);
    }

    private const string rewrite = "ALTER TABLE t ALTER id TYPE BIGINT USING id+1000";
    private const string build = "CREATE INDEX ix ON t(id)";
    private const string copy = "CREATE TABLE target AS SELECT id FROM t";

    /// <summary>
    /// Fail each wait from reservation through publication and logical commit. A one-byte
    /// limit makes the root and all three copy brackets cross the limit independently.
    /// </summary>
    /// <param name="ddl">The operation that copies the rows or builds the tree.</param>
    /// <param name="survives">Whether the failed sync's journal bytes survive the reopen.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Offline: each failed copy confirmation is unconfirmed and recovery leaves only complete objects")]
    [InlineData(rewrite, false)]
    [InlineData(rewrite, true)]
    [InlineData(build, false)]
    [InlineData(build, true)]
    [InlineData(copy, false)]
    [InlineData(copy, true)]
    public async Task Ddl_CopyWaitFails_ShouldBeUnconfirmedAndRecoverWholeObjectsAsync(string ddl, bool survives)
    {
        // Arrange: one reservation, the crossing brackets, publication and one logical commit.
        // CTAS commits its builder before publication. The other two commit the statement after it.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        const int rows = 130;
        int crossings = (rows + 63) / 64 + (ddl == build ? 1 : 0);
        int publication = crossings + (ddl == copy ? 3 : 2);
        for (int wait = 1; wait <= crossings + 3; wait++)
        {
            var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true) { LoseUnconfirmedJournalOnReopen = !survives };
            await using var engine = SqlDatabaseEngine.Create("copy-waits", QuietOptions(strategy));
            var database = await engine.CreateDatabaseAsync("ddl", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', Enumerable.Range(1, rows).Select(id => $"({id})")),
                cancellationToken: token);
            ulong original = database.Catalog.Tables.Single().ObjectId;
            ulong candidate = database.Catalog.NextReservedIdentity;
            database.DataStorage.PendingCommitByteLimit = 1;

            // Act
            DatabaseTransactionCommitUnconfirmedException error;
            using (var fault = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1, wait - 1, "ddl"))
            {
                error = await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                    await session.ExecuteAsync(ddl, cancellationToken: token), $"wait {wait}");
                fault.Remaining.ShouldBe(0);
                fault.Attempts.ShouldBe(wait);
            }

            // Assert: a crossing confirms physical commits even when publication has yet to start.
            database.IsOffline.ShouldBeTrue();
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
            if (wait > 1 && wait <= crossings + 1)
            {
                StorageOfflineException.Find(error).ShouldNotBeNull().CommitRecordWritten.ShouldBeTrue();
            }
            var reopened = await engine.OpenDatabaseAsync("ddl", token);
            await ReclamationWait.DrainReclamationAsync(reopened, token);
            bool published = wait > publication || wait == publication && survives;
            bool replaced = published && ddl == rewrite;
            reopened.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
            table.ObjectId.ShouldBe(replaced ? candidate : original);
            await using var reader = await reopened.CreateSessionAsync(token);
            await CheckRowsAsync("t", replaced ? 1001 : 1);
            reopened.Catalog.TryGetTable("dbo", "target", out var target).ShouldBe(published && ddl == copy);
            if (target is not null)
            {
                target.ObjectId.ShouldBe(candidate);
                await CheckRowsAsync("target", 1);
            }
            var registrations = reopened.Catalog.GetIndexRegistrations();
            registrations.Count.ShouldBe(published && ddl == build ? 1 : 0);
            reopened.Catalog.GetIndexes(table.ObjectId).Count.ShouldBe(registrations.Count);
            if (registrations.Count != 0)
            {
                var registration = registrations.Single();
                reopened.IndexManager.PageOwner(registration).ShouldBe(candidate);
                await ReclamationWait.ReadSurvivingTreeAsync(reopened, registration, rows, token);
            }
            reopened.Catalog.CaptureTableReclamations().ShouldBeEmpty();
            SqlTableReclamationTests.AssertPageAccounting(reopened, !published ? candidate : replaced ? original : null);

            async Task CheckRowsAsync(string name, int first)
            {
                await using var result = (DatabaseResultSet)await reader.ExecuteAsync($"SELECT id FROM {name} ORDER BY id", cancellationToken: token);
                var ids = new List<int>();
                await foreach (var row in result.GetRowsAsync(token)) { ids.Add(Convert.ToInt32(row.GetValue(0))); }
                ids.ShouldBe(Enumerable.Range(first, rows));
            }
        }
    }

    /// <summary>
    /// A DDL statement that meets an offline storage before it committed anything is refused, not
    /// unconfirmed (#1272): here <c>DROP TABLE</c> waits for its table's exclusive lock behind an
    /// open writer when another statement's commit fsync fails and takes the database offline,
    /// which ends the lock wait. Nothing of the drop was written, and the reopen keeps the table.
    /// Before #1272 every self-committing statement that met the offline storage was reported as
    /// unconfirmed, this one included, so a caller looked for an effect that cannot exist. A
    /// statement is refused this way in PostgreSQL too: only the commit record's flush, inside the
    /// commit's critical section, leaves an outcome unknown (<c>RecordTransactionCommit</c>,
    /// <c>src/backend/access/transam/xact.c:1470-1583</c>); an error before it aborts the transaction.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Offline: a DDL statement refused before it committed anything is offline, not unconfirmed")]
    public async Task Ddl_RefusedBeforeItCommittedAnything_ShouldBeOfflineNotUnconfirmed()
    {
        // Arrange: an open writer holds the table, and the drop waits for its exclusive lock.
        const string name = "ddl";
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", QuietOptions(strategy));
        var database = await engine.CreateDatabaseAsync(name);
        await using (var setup = await database.CreateSessionAsync())
        {
            await setup.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)");
            await setup.ExecuteAsync("CREATE TABLE u (id INT NOT NULL)");
            await setup.ExecuteAsync("INSERT INTO t (id) VALUES (1), (2)");
        }

        await using var writer = await database.CreateSessionAsync();
        await using var ddl = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        _ = await writer.BeginTransactionAsync();
        await writer.ExecuteAsync("INSERT INTO t (id) VALUES (3)");
        // The check waits until the drop queues for a lock, or ends (#2273): a drop that queued
        // cannot end while the writer holds the table.
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var waits = new LockWaitListener(name)
        {
            Observed = written =>
            {
                if (written.EventName == "LockWaitStart") { queued.TrySetResult(); }
            },
        };
        var drop = ddl.ExecuteAsync("DROP TABLE t").AsTask();
        await Task.WhenAny(drop, queued.Task).WaitAsync(_timeout);
        bool dropWaited = !drop.IsCompleted;

        // Act: another statement's commit fsync fails, which takes the database offline.
        using (var failures = FaultInjectingJournalSqlStorageStrategy.FailJournalFlushes(1, databaseName: name))
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () => await other.ExecuteAsync("INSERT INTO u (id) VALUES (1)"));
        }

        var refused = await Should.ThrowAsync<DatabaseException>(async () => await drop.WaitAsync(_timeout));
        var reopened = await engine.OpenDatabaseAsync(name);
        await using var observer = await reopened.CreateSessionAsync();

        // Assert: refused with the offline code, and the table is still there.
        dropWaited.ShouldBeTrue();
        var offline = refused.ShouldBeOfType<DatabaseOfflineException>();
        offline.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        offline.Diagnostics.ShouldContain(d => d.Code == "CS04004");
        offline.Message.ShouldStartWith("Database 'ddl' is offline", Case.Sensitive);
        (await Scalar(observer, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 't'")).ShouldBe(1L);
        (await Scalar(observer, "SELECT COUNT(*) FROM t")).ShouldBe(2L);
    }

    /// <summary>
    /// A storage failure during maintenance leaves a confirmed DROP successful and its
    /// durable intent available for reclamation on reopen.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Offline: a confirmed DROP survives a later maintenance failure and reclaims on reopen")]
    public async Task DropTable_OfflineAfterCatalogCommit_ShouldRemainConfirmedAndResumeCleanup()
    {
        // Arrange a table with rows to reclaim.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        const string name = "ddl";
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", QuietOptions(strategy));
        var database = await engine.CreateDatabaseAsync(name);
        await using (var setup = await database.CreateSessionAsync())
        {
            await setup.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)");
            await setup.ExecuteAsync("INSERT INTO t (id) VALUES (1), (2)");
        }

        // An older statement fences reclamation without holding the write gate.
        await using var ddl = await database.CreateSessionAsync();
        ulong owner = database.Catalog.Tables.Single().ObjectId;
        long epoch = database.TableReclamation.EnterStatement();
        bool catalogCommitted;
        try
        {
            await ddl.ExecuteAsync("DROP TABLE t", cancellationToken: timeout.Token).AsTask().WaitAsync(timeout.Token);
            catalogCommitted = !database.Catalog.TryGetTable("dbo", "t", out _);
            database.TableReclamation.ReclaimedPages.ShouldBe(0);

            // Act: storage goes offline after DROP returned, before reclamation.
            var failure = new IOException("Injected journal flush failure.");
            database.DataStorage.TakeOffline(StorageOfflineCause.WriteAheadFlushFailures, "Journal flush worker failed.", failure).ShouldBeTrue();
            database.DataStorage.OfflineError.ShouldNotBeNull().InnerException.ShouldBeSameAs(failure);
        }
        finally { database.TableReclamation.ExitStatement(epoch); }
        var reopened = await engine.OpenDatabaseAsync(name);
        await using var observer = await reopened.CreateSessionAsync();

        // Assert: the confirmed unpublication survived, with all outstanding space reclaimed.
        catalogCommitted.ShouldBeTrue();
        (await Scalar(observer, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 't'")).ShouldBe(0L);
        await ReclamationWait.WaitDoneAsync(reopened, [owner], timeout.Token);
        reopened.DataStorage.FreeSpaceMap.FreePageCount.ShouldBe(
            reopened.DataStorage.PageManager.PageCount - 1 - reopened.DataStorage.GetOwnerPages(0).Count);
    }

    /// <summary>
    /// A DDL statement whose only durable steps leave nothing a reopened database shows is refused,
    /// not unconfirmed (#1272): here <c>CREATE TABLE</c> has committed its table's identity
    /// reservation, which persists only the object-id counter, and is about to build its
    /// primary-key tree when the database goes offline. The table could never
    /// be published, so the caller is told the statement was refused and may retry it. The
    /// reservation did commit: the next table created after the reopen skips its identity.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Offline: a CREATE TABLE refused after its identity reservation and before its publish is offline, not unconfirmed")]
    public async Task Ddl_OfflineAfterTheReservationBeforeThePublish_ShouldBeOfflineNotUnconfirmed()
    {
        // Arrange a table whose identity the test measures from.
        const string name = "ddl";
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("sql-engine", QuietOptions(strategy));
        var database = await engine.CreateDatabaseAsync(name);
        await using (var setup = await database.CreateSessionAsync())
        {
            await setup.ExecuteAsync("CREATE TABLE t (id INT NOT NULL)");
        }

        database.Catalog.TryGetTable("dbo", "t", out var existing).ShouldBeTrue();
        // Hold CREATE after both identity reservations, before its first tree bracket.
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        database.Catalog.IndexBuildStarted += _ => { entered.Set(); release.Wait(_timeout); };
        await using var ddl = await database.CreateSessionAsync();
        var create = DedicatedTestTask.Run(async () => await ddl.ExecuteAsync("CREATE TABLE u (id INT PRIMARY KEY)"));
        try
        {
            entered.Wait(_timeout).ShouldBeTrue();
            create.IsCompleted.ShouldBeFalse();

            // Act
            var failure = new IOException("Injected journal flush failure.");
            database.DataStorage.TakeOffline(StorageOfflineCause.WriteAheadFlushFailures, "Journal flush worker failed.", failure).ShouldBeTrue();
            database.DataStorage.OfflineError.ShouldNotBeNull().InnerException.ShouldBeSameAs(failure);
        }
        finally { release.Set(); }
        var refused = await Should.ThrowAsync<DatabaseException>(async () => await create.WaitAsync(_timeout));
        var reopened = await engine.OpenDatabaseAsync(name);
        await using var observer = await reopened.CreateSessionAsync();
        await observer.ExecuteAsync("CREATE TABLE v (id INT NOT NULL)");

        // Assert: refused with the offline code, the table absent after the reopen, and the
        // reservation's identity never reused.
        var offline = refused.ShouldBeOfType<DatabaseOfflineException>();
        offline.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        offline.Diagnostics.ShouldContain(d => d.Code == "CS04004");
        offline.Message.ShouldStartWith("Database 'ddl' is offline", Case.Sensitive);
        (await Scalar(observer, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = 'u'")).ShouldBe(0L);
        reopened.Catalog.TryGetTable("dbo", "v", out var next).ShouldBeTrue();
        // The failed table and its separately owned primary tree both consume identities.
        next.ObjectId.ShouldBe(existing.ObjectId + 3);
    }

    /// <summary>
    /// One database's statement holds its apply gate while another database of the engine is
    /// written well past its checkpoint size. The checkpoint worker does not wait for the busy
    /// gate. It defers BEGIN to the statement's end and keeps checkpointing the other database,
    /// whose journal stays near its size. When the statement ends, the worker can publish the
    /// captured redo point (#1254, probe P7). The bounds are ratios to the size and to
    /// what was written.
    /// </summary>
    /// <remarks>
    /// The written database's journal is bounded the way
    /// <see cref="CheckpointJournalSize_SustainedWrites_ShouldKeepTheJournalBounded"/> bounds it:
    /// by the journal written per truncation, over forty sizes. A worker that waited for the busy
    /// gate would truncate nothing. The largest length alone, over ten sizes, reached 4.06 sizes
    /// once in twelve runs of the whole suite pinned to three cores. The written database's rows
    /// carry the sustained-write test's 6,000-character payload: since storage format 3 (#1253) a
    /// 150-character row journals so little that forty sizes took two writers on three cores from
    /// 32 seconds to more than a minute, where the larger rows take 3 to 11.
    /// </remarks>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Checkpoint trigger: a long statement in one database does not hold up another database's checkpoints")]
    public async Task CheckpointJournalSize_LongStatementInAnotherDatabase_ShouldKeepTheJournalBounded()
    {
        // Arrange: a time backstop far out of the way, so only the size can trigger.
        const long size = 4 * 1024 * 1024;
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions
        {
            StorageStrategy = strategy,
            CheckpointJournalSize = size,
            CheckpointInterval = TimeSpan.FromHours(1),
        });
        var busy = await engine.CreateDatabaseAsync("busy");
        var written = await engine.CreateDatabaseAsync("written");
        await using (var setup = await written.CreateSessionAsync())
        {
            await setup.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, payload VARCHAR(6000))");
        }

        await using (var setup = await busy.CreateSessionAsync())
        {
            await setup.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, payload VARCHAR(200))");
            for (int i = 0; i < 20; i++)
            {
                await setup.ExecuteAsync($"INSERT INTO t (id, payload) VALUES ({i}, '{new string('x', 150)}')");
            }
        }

        // One statement holds the busy database's gate, and only then does the database become due
        // by size, so the checkpoint worker cannot checkpoint it before the gate is held (a race
        // that left the journal near-empty on a fast Linux runner).
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = await busy.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var statement = busy.Coordinator.ApplyStatementAsync<bool>(context, async _ =>
        {
            entered.SetResult();
            await release.Task;
            return true;
        }, durable: false).AsTask();
        await entered.Task.WaitAsync(_timeout);
        busy.DataStorage.CheckpointJournalSize = 1;
        long busyJournalWhileHeld = busy.DataStorage.JournalLength;
        busyJournalWhileHeld.ShouldBeGreaterThan(1024, "the busy database's journal must hold its inserts before the deferred checkpoint");

        using var stop = new CancellationTokenSource();
        string payload = new('x', 6000);
        var writers = Enumerable.Range(0, 2).Select(writer => DedicatedTestTask.Run(async () =>
        {
            await using var session = await written.CreateSessionAsync();
            for (int i = 0; !stop.IsCancellationRequested && strategy.JournalCounters(written.Name.ToString()).Written < 40 * size; i++)
            {
                await session.ExecuteAsync($"INSERT INTO t (id, payload) VALUES ({writer * 10_000_000 + i}, '{payload}')");
            }
        })).ToArray();

        // Act: observe exact stream counters until forty sizes went through the journal, counting
        // the checkpoints that truncated it.
        var journal = await JournalSamples.CollectAsync(() => strategy.JournalCounters(written.Name.ToString()), 40 * size, Task.WhenAll(writers));
        stop.Cancel();
        await Task.WhenAll(writers).WaitAsync(_timeout);
        bool heldThroughout = !statement.IsCompleted;

        release.SetResult();
        await statement.WaitAsync(_timeout);
        // The statement must capture its redo point before returning. The lane
        // must publish it without another client append to wake the worker.
        busy.DataStorage.JournalBytesSinceCheckpoint.ShouldBe(0);
        (await Eventually(() => busy.DataStorage.JournalBytesRetained == 0)).ShouldBeTrue();
        long busyJournalAfterTheStatement = busy.DataStorage.JournalLength;
        await busy.Coordinator.CommitAsync(context);

        // Assert: tens of journal sizes went through the written database while the busy one held
        // its gate, and checkpoints truncated its journal before it held four sizes on average.
        string measured = journal.Describe(size);
        heldThroughout.ShouldBeTrue();
        journal.Written.ShouldBeGreaterThanOrEqualTo(40 * size, measured);
        journal.WrittenPerTruncation(size).ShouldBeLessThan(4.0, measured);

        // Assert: the busy database now retains only its checkpoint record.
        busyJournalAfterTheStatement.ShouldBeLessThan(busyJournalWhileHeld / 10, $"journal of {busyJournalWhileHeld} bytes while the gate was held");
        engine.State.ShouldBe(EngineState.Running);
    }

    /// <summary>
    /// The rollback's undo cannot run for a while, so it is deferred and the version-purge worker's
    /// retries fail too: the engine reports Faulted. Once the fault clears the next retry completes
    /// the undo, the waiting writer proceeds, and the engine reports Running again instead of
    /// staying Faulted for good (#1226, probe P8). The fault is a data file that refuses
    /// reads while the buffer pool holds none of its pages; until #1252 it was a device refusing
    /// journal writes, which now takes the database offline instead.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Deferred undo: a fault that clears leaves the engine Running once the retry completes")]
    public async Task RollbackAsync_UndoFailsUntilTheFaultClears_ShouldReturnTheEngineToRunning()
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions
        {
            StorageStrategy = strategy,
            MaintenanceInterval = TimeSpan.FromSeconds(1),
            CheckpointInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("undo-fault");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (2, 20)");

        // Act: the pool keeps one page, the shared space's first, not the table's; the data file
        // refuses reads until the worker's retry has failed.
        int capacity = database.DataStorage.BufferPoolCapacity;
        database.DataStorage.BufferPoolCapacity = 1;
        using (database.DataStorage.PageManager.GetPage((Assimalign.Cohesion.Database.Storage.PageId)1L))
        {
        }

        strategy.FailEveryDataRead = true;
        await transaction.RollbackAsync();
        bool deferred = database.Coordinator.NextDeferredUndoRetry is not null;
        bool faulted = await Eventually(() => engine.State == EngineState.Faulted);
        strategy.FailEveryDataRead = false;
        database.DataStorage.BufferPoolCapacity = capacity;
        await other.ExecuteAsync("DROP TABLE t").AsTask().WaitAsync(_timeout);
        bool recovered = await Eventually(() => engine.State == EngineState.Running);

        // Assert
        deferred.ShouldBeTrue();
        faulted.ShouldBeTrue();
        recovered.ShouldBeTrue();
        database.Coordinator.NextDeferredUndoRetry.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Buffer pool: the database gets one 32 MiB pool by default")]
    public async Task BufferPoolCapacity_Default_ShouldSizeOnePool()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("pool");

        // Act & Assert
        new SqlDatabaseEngineOptions().BufferPoolCapacity.ShouldBe(32L * 1024 * 1024);
        database.DataStorage.BufferPoolCapacity.ShouldBe(4096);
        engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(database.DataStorage);
        database.DataStorage.CheckpointJournalSize.ShouldBe(256L * 1024 * 1024);
        new SqlDatabaseEngineOptions().CheckpointInterval.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Buffer pool: a configured capacity reaches the data file set of created and reopened databases")]
    public async Task BufferPoolCapacity_Configured_ShouldReachCreatedAndReopenedDatabases()
    {
        // Arrange
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        var options = new SqlDatabaseEngineOptions { StorageStrategy = strategy, BufferPoolCapacity = 2 * 1024 * 1024 };
        var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var created = await engine.CreateDatabaseAsync("sized");
        int createdPages = created.DataStorage.BufferPoolCapacity;
        await engine.DisposeAsync();

        // Act
        await using var reopenedEngine = SqlDatabaseEngine.Create("sql-engine", options);
        var reopened = await reopenedEngine.OpenDatabaseAsync("sized");

        // Assert
        createdPages.ShouldBe(256);
        reopened.DataStorage.BufferPoolCapacity.ShouldBe(256);
    }

    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Builder: the engine builder carries the buffer pool and checkpoint size to the engine it builds")]
    public async Task CreateBuilder_StorageOptions_ShouldReachTheBuiltEngine()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("storage-options");
        long defaultPool = builder.Options.BufferPoolCapacity;
        long defaultSize = builder.Options.CheckpointJournalSize;
        builder.Options.BufferPoolCapacity = 2 * 1024 * 1024;
        builder.Options.CheckpointJournalSize = 8 * 1024 * 1024;

        // Act
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("built");

        // Assert
        defaultPool.ShouldBe(32L * 1024 * 1024);
        defaultSize.ShouldBe(256L * 1024 * 1024);
        database.DataStorage.BufferPoolCapacity.ShouldBe(256);
        database.DataStorage.CheckpointJournalSize.ShouldBe(8L * 1024 * 1024);
    }

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Options: an invalid buffer pool or checkpoint size is refused at creation")]
    [InlineData(0L, 0L)]
    [InlineData(512L * 1024, 0L)]
    [InlineData(1024L * 1024 + 1, 0L)]
    [InlineData(32L * 1024 * 1024, -1L)]
    public void Create_InvalidStorageOptions_ShouldBeRefused(long bufferPoolCapacity, long checkpointJournalSize)
    {
        // Arrange
        var options = new SqlDatabaseEngineOptions
        {
            BufferPoolCapacity = bufferPoolCapacity,
            CheckpointJournalSize = checkpointJournalSize,
        };

        // Act
        var error = Should.Throw<ArgumentOutOfRangeException>(() => SqlDatabaseEngine.Create("sql-engine", options));

        // Assert
        error.ParamName.ShouldBe(checkpointJournalSize < 0 ? nameof(SqlDatabaseEngineOptions.CheckpointJournalSize) : nameof(SqlDatabaseEngineOptions.BufferPoolCapacity));
    }

    /// <summary>
    /// Under a sustained write load the journal-size trigger keeps the journal
    /// near its configured size: the checkpoint worker wakes on the size and the coordinator's
    /// checkpoint waits for the statement apply gate, so the load cannot keep it out (#1254).
    /// The bounds are ratios to the configured size and to what was written, never an absolute
    /// time: the test runs until forty sizes of journal were written, under a hang guard of
    /// minutes. The rows carry a 6,000-character payload: since storage format 3 (#1253) an insert
    /// journals the bytes it changed rather than two 8 KiB images of each page it touched, so with
    /// small rows forty sizes of journal took several times as many statements as before.
    /// </summary>
    /// <remarks>
    /// The test counts the checkpoints that truncated the journal and bounds the journal written
    /// per truncation: on average a checkpoint must truncate it before it holds four sizes. Without
    /// the trigger nothing truncates it, and the one length holds all forty. The largest length
    /// alone measured the scheduler as much as the trigger: on a loaded three-core machine one
    /// checkpoint could wait long enough for the four writers to append several sizes, and that
    /// one cycle took the peak past four sizes while the journal written per truncation stayed
    /// under two. The peak is reported, not bounded.
    /// </remarks>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Checkpoint trigger: the journal stays bounded under a sustained write load")]
    public async Task CheckpointJournalSize_SustainedWrites_ShouldKeepTheJournalBounded()
    {
        // Arrange: a time backstop far out of the way, so only the size can trigger.
        const long size = 4 * 1024 * 1024;
        var strategy = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("sql-engine", new SqlDatabaseEngineOptions
        {
            StorageStrategy = strategy,
            CheckpointJournalSize = size,
            CheckpointInterval = TimeSpan.FromHours(1),
        });
        var database = await engine.CreateDatabaseAsync("bounded");
        await using (var setup = await database.CreateSessionAsync())
        {
            await setup.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, payload VARCHAR(6000))");
        }

        using var stop = new CancellationTokenSource();
        string payload = new('x', 6000);
        long inserted = 0;
        var writers = Enumerable.Range(0, 4).Select(writer => DedicatedTestTask.Run(async () =>
        {
            await using var session = await database.CreateSessionAsync();
            for (int i = 0; !stop.IsCancellationRequested && strategy.JournalCounters(database.Name.ToString()).Written < 40 * size; i++)
            {
                await session.ExecuteAsync($"INSERT INTO t (id, payload) VALUES ({writer * 10_000_000 + i}, '{payload}')");
                Interlocked.Increment(ref inserted);
            }
        })).ToArray();

        // Act: read exact stream counters while writers stop at forty journal sizes,
        // counting the checkpoints that truncated it.
        var journal = await JournalSamples.CollectAsync(() => strategy.JournalCounters(database.Name.ToString()), 40 * size, Task.WhenAll(writers));
        stop.Cancel();
        await Task.WhenAll(writers).WaitAsync(_timeout);

        // Assert: tens of journal sizes were written, and checkpoints truncated the journal before
        // it held four sizes on average.
        string measured = journal.Describe(size);
        journal.Written.ShouldBeGreaterThanOrEqualTo(40 * size, measured);
        journal.WrittenPerTruncation(size).ShouldBeLessThan(4.0, measured);
        Interlocked.Read(ref inserted).ShouldBeGreaterThan(0);
        engine.State.ShouldBe(EngineState.Running, measured);
    }

    /// <summary>
    /// A refused undo retries on the coordinator's own schedule, independently of full maintenance.
    /// A recorded undo-only worker completion and the next writer prove release; elapsed time is diagnostic.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Deferred undo: a transient undo failure releases the writer through an undo-only worker pass")]
    public async Task RollbackAsync_TransientUndoFailure_ShouldReleaseTheWriterAfterRecordedUndoRetry()
    {
        // Arrange
        var maintenance = TimeSpan.FromHours(1);
        var options = new SqlDatabaseEngineOptions
        {
            StorageStrategy = new FaultInjectingJournalSqlStorageStrategy(),
            MaintenanceInterval = maintenance,
        };
        await using var engine = SqlDatabaseEngine.Create("sql-engine", options);
        var database = await engine.CreateDatabaseAsync("undo-retry");
        await using var session = await database.CreateSessionAsync();
        await using var other = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT NOT NULL, val INT NOT NULL)");
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (1, 10)");
        var transaction = await session.BeginTransactionAsync();
        await session.ExecuteAsync("INSERT INTO t (id, val) VALUES (2, 20)");

        // Act: another storage bracket holds every page while the rollback runs, so the undo's
        // bracket cannot touch the first page it undoes and the undo is deferred with
        // the writer's locks held; the pages are released at once. (Until #1252 a failed journal
        // write was the transient fault; a journal write failure now takes the database offline.)
        using var undo = CheckpointPace.ObserveDeferredUndo(
            engine.Workers.OfType<DatabaseVersionPurgeWorker<SqlDatabase>>().Single(), database.Name, database.Coordinator.DeferredUndoRetryDelay);
        var watch = Stopwatch.StartNew();
        using (PageWriteLockHolder.LockEveryPage(database.DataStorage))
        {
            await transaction.RollbackAsync();
            database.Coordinator.VersionStore.PendingAbortedPurges.ShouldNotBeEmpty();
            database.Coordinator.NextDeferredUndoRetry.ShouldNotBeNull("the refused undo must be scheduled while its pages stay held");
        }

        // DROP TABLE needs the table's exclusive lock, which the writer's intent lock holds.
        await other.ExecuteAsync("DROP TABLE t").AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        watch.Stop();
        await undo.VerifyAsync();

        // Assert
        options.DeferredUndoRetryDelay.ShouldBe(TimeSpan.FromMilliseconds(100));
        database.Coordinator.DeferredUndoRetryDelay.ShouldBe(options.DeferredUndoRetryDelay);
        transaction.State.ShouldBe(TransactionState.RolledBack);
        database.Coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        engine.State.ShouldBe(EngineState.Running, $"writer released after {watch.Elapsed}");
    }

    // Options whose background workers stay out of the way: only the passes a test runs itself
    // write anything back or checkpoint.
    private static SqlDatabaseEngineOptions QuietOptions(FaultInjectingJournalSqlStorageStrategy strategy) => new()
    {
        StorageStrategy = strategy,
        CheckpointInterval = TimeSpan.FromHours(1),
        PageWriteBackInterval = TimeSpan.FromHours(1),
        MaintenanceInterval = TimeSpan.FromHours(1),
    };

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

    private static async Task<long> Scalar(SqlDatabaseSession session, string query)
    {
        var result = await session.ExecuteAsync(query);
        var set = result.ShouldBeAssignableTo<DatabaseResultSet>().ShouldNotBeNull();
        await using (set)
        {
            await foreach (var row in set.GetRowsAsync())
            {
                return Convert.ToInt64(row.GetValue(0));
            }
        }

        throw new InvalidOperationException($"'{query}' returned no row.");
    }

    private static async Task<List<long>> Ids(SqlDatabaseSession session)
    {
        var ids = new List<long>();
        var result = await session.ExecuteAsync("SELECT id FROM users ORDER BY id");
        if (result is DatabaseResultSet set)
        {
            await using (set)
            {
                await foreach (var row in set.GetRowsAsync())
                {
                    ids.Add(Convert.ToInt64(row.GetValue(0)));
                }
            }
        }

        return ids;
    }
}
