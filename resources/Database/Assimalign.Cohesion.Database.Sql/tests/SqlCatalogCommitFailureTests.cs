using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCatalogCommitFailureTests
{
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Function publication failure fences the committed catalog")]
    public async Task ReplaceFunctionAsync_PublicationFails_ShouldFenceAndRecoverDefinitionAsync()
    {
        // Arrange
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var backup = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(data, journal, backup, "function-publication");
        var catalog = SqlTestCatalog.Open(storage);
        var original = Function("1");
        await catalog.CreateFunctionAsync(original);
        ulong generation = catalog.DdlGeneration;
        ulong observed = 0;
        var injected = new InvalidOperationException("Injected definition publication failure.");

        // Act
        var failure = await Should.ThrowAsync<StorageOfflineException>(async () =>
            await catalog.ReplaceFunctionAsync(original, Function("2"), null, () =>
            {
                observed = catalog.BindingGeneration.Definition;
                throw injected;
            }, CancellationToken.None));

        // Assert
        observed.ShouldBe(generation + 1);
        storage.IsOffline.ShouldBeTrue();
        storage.OfflineError!.Cause.ShouldBe(StorageOfflineCause.ProvisioningFailure);
        failure.CommitRecordWritten.ShouldBeTrue();
        failure.Cause.ShouldBe(storage.OfflineError.Cause);
        failure.Message.ShouldBe(storage.OfflineError.Message);
        failure.InnerException.ShouldBeSameAs(injected);
        storage.OfflineError.InnerException.ShouldBeSameAs(injected);
        Should.Throw<StorageOfflineException>(() => _ = catalog.Functions);
        using var recovered = SqlTestCatalog.OpenStorage(new MemoryStream(data.ToArray()),
            new MemoryStream(journal.ToArray()), new MemoryStream(backup.ToArray()));
        var reopened = SqlTestCatalog.Open(recovered);
        reopened.DdlGeneration.ShouldBe(observed);
        reopened.Functions.Single().Body.ShouldBe("2");
    }

    private static SqlCatalogFunction Function(string body) => new("f", "\"F\"()", [], [], "INT", "IMMUTABLE",
        false, body, [], DatabaseObjectOwner.Adhoc, null);

    /// <summary>
    /// Database creation and explicit transactions report a failed catalog publication
    /// to the caller as an unconfirmed commit.
    /// </summary>
    /// <param name="create">Whether to fail creation or a sequence reservation.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A catalog publication failure reaches the caller as an unconfirmed commit")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publish_CatalogFailure_ShouldReportUnconfirmedCommitAsync(bool create)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("publication-outcome", new());
        await using var session = create ? null : await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        if (session is not null)
        {
            await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
            await session.ExecuteAsync("BEGIN", cancellationToken: token);
        }
        var injected = new InvalidOperationException("Catalog publication failed.");

        // Act
        DatabaseTransactionCommitUnconfirmedException error;
        SqlCatalog.PublicationFault = injected;
        try
        {
            error = await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
            {
                if (session is null) { await engine.CreateDatabaseAsync("db", token); }
                else { await session.ExecuteAsync("SELECT nextval('s')", cancellationToken: token); }
            });
        }
        finally { SqlCatalog.PublicationFault = null; }

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        var offline = error.InnerException.ShouldBeOfType<StorageOfflineException>();
        offline.CommitRecordWritten.ShouldBeTrue();
        offline.InnerException.ShouldBeSameAs(injected);
    }

    /// <summary>
    /// Queue a reader during publication. On failure, hold the journal lock until the
    /// writer is waiting for it and check that the reader still cannot enter the image.
    /// </summary>
    /// <param name="sessionRead">Whether to read through a session.</param>
    /// <param name="fail">Whether publication fails.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A queued reader sees a complete publication or an offline database")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ReplaceFunctionAsync_ReaderDuringPublication_ShouldObserveCompleteImageOrRefusalAsync(bool sessionRead, bool fail)
    {
        // Arrange
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = limit.Token;
        var strategy = new CatalogPublicationStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("queued-publication", new()
        {
            StorageStrategy = strategy, Durability = StorageCommitDurability.Synchronous,
            CheckpointJournalSize = 0, CheckpointInterval = TimeSpan.FromHours(1)
        });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(v INT)", cancellationToken: token);
        var storage = SqlTestCatalog.Storage(database);
        var catalog = database.Catalog;
        var original = Function("1");
        await catalog.CreateFunctionAsync(original, token);
        ulong generation = catalog.DdlGeneration;
        catalog.CaptureSnapshot().Functions.Single().ShouldBeSameAs(original);
        var injected = new InvalidOperationException("Publication failed.");
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        using var flushHeld = new ManualResetEventSlim();
        using var resumeFlush = new ManualResetEventSlim();
        var throwing = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = DedicatedTestTask.Run(() => Record.Exception(() =>
        {
            catalog.ReplaceFunctionAsync(original, Function("2"), null, () =>
            {
                entered.Set();
                finish.Wait(token);
                if (fail)
                {
                    throwing.SetResult(Thread.CurrentThread);
                    throw injected;
                }
            }, token).GetAwaiter().GetResult();
        }), token);
        Task? flush = null;
        Task<Exception>? reader = null;
        try
        {
            // Act
            entered.Wait(token);
            reader = DedicatedTestTask.Run(() => Record.Exception(() =>
            {
                reading.SetResult(Thread.CurrentThread);
                if (sessionRead)
                {
                    session.ExecuteAsync("SELECT * FROM t", cancellationToken: token).GetAwaiter().GetResult();
                    return;
                }
                var snapshot = catalog.CaptureSnapshot();
                snapshot.Functions.Single().Body.ShouldBe("2");
                catalog.DdlGeneration.ShouldBe(generation + 1);
            }), token);
            WaitForBlock(await reading.Task.WaitAsync(token), token);
            reader.IsCompleted.ShouldBeFalse();
            if (fail)
            {
                strategy.Journal.BeforeFlush = () => { flushHeld.Set(); resumeFlush.Wait(token); };
                flush = DedicatedTestTask.Run(() => storage.WriteAheadJournal.Flush(forceDurable: true), token);
                flushHeld.Wait(token);
                finish.Set();
                WaitForBlock(await throwing.Task.WaitAsync(token), token);

                // Assert the fence still owns the image while waiting for the journal.
                bool acquired = Monitor.TryEnter(ImageMonitor(catalog));
                if (acquired) { Monitor.Exit(ImageMonitor(catalog)); }
                acquired.ShouldBeFalse();
                reader.IsCompleted.ShouldBeFalse();
            }
        }
        finally
        {
            finish.Set();
            resumeFlush.Set();
            if (flush is not null) { await flush.WaitAsync(token); }
            strategy.Journal.BeforeFlush = null;
            await writer.WaitAsync(token);
            if (reader is not null) { await reader.WaitAsync(token); }
        }

        // Assert
        var outcome = await writer;
        var refusal = await reader;
        if (!fail)
        {
            outcome.ShouldBeNull();
            refusal.ShouldBeNull();
            return;
        }
        outcome.ShouldBeOfType<StorageOfflineException>().CommitRecordWritten.ShouldBeTrue();
        if (sessionRead)
        {
            refusal.ShouldBeOfType<DatabaseOfflineException>().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS04004");
        }
        else { refusal.ShouldBeOfType<StorageOfflineException>().CommitRecordWritten.ShouldBeFalse(); }
    }

    private static void WaitForBlock(Thread thread, CancellationToken token)
    {
        while ((thread.ThreadState & ThreadState.WaitSleepJoin) == 0)
        {
            token.ThrowIfCancellationRequested();
            thread.IsAlive.ShouldBeTrue();
            Thread.Yield();
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_sync")]
    private static extern ref object ImageMonitor(SqlCatalog catalog);

    /// <summary>
    /// A failed enum write must remove the weak marks placed on its dependent tables.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Failed enum commit removes the kept table version")]
    public async Task AlterEnumAsync_FailureBeforeAppend_ShouldRemoveKeptVersionAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("enum-mark", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TYPE mood AS ENUM ('blue')", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE t(v mood)", cancellationToken: token);
        var catalog = database.Catalog;
        var table = catalog.Tables.Single();
        var original = catalog.Domains.Single();
        table.Columns.Single().Enum.ShouldBeSameAs(original.Enum);
        var injected = new InvalidOperationException("Enum commit failed.");
        var storage = SqlTestCatalog.Storage(database);
        bool marked = false;
        SetCommitting(storage, _ =>
        {
            marked = catalog.IsTruncatedTable(table);
            throw injected;
        });

        // Act
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(async () =>
                await session.ExecuteAsync("ALTER TYPE mood ADD VALUE 'green'", cancellationToken: token));
        }
        finally { SetCommitting(storage, null); }

        // Assert
        failure.ShouldBeSameAs(injected);
        marked.ShouldBeTrue();
        catalog.IsTruncatedTable(table).ShouldBeFalse();
        catalog.Domains.Single().ShouldBeSameAs(original);
        catalog.Tables.Single().ShouldBeSameAs(table);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_TransactionCommitting")]
    private static extern void SetCommitting(global::Assimalign.Cohesion.Database.Storage.Storage storage, Action<StorageTransaction>? callback);

    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Unconfirmed catalog commit: both database file sets stay offline until recovery")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_CatalogDurabilityWaitFails_ShouldFenceDatabaseAndRecover(bool scriptState)
    {
        // Arrange: the grouped callback runs only after the commit record is appended.
        // Keep its bytes to exercise recovery's committed outcome deterministically.
        var strategy = new FaultInjectingJournalSqlStorageStrategy(durable: true);
        await using var engine = SqlDatabaseEngine.Create("catalog-fail-stop", new SqlDatabaseEngineOptions
        {
            StorageStrategy = strategy,
            Durability = StorageCommitDurability.Grouped,
        });
        var database = await engine.CreateDatabaseAsync("catalog-failure", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        ulong generation = database.Catalog.DdlGeneration;
        var target = new SqlCatalogScriptState(new string('b', 64), generation);
        int pending = 0;
        database.CatalogStorage.OnCommitPending = () =>
        {
            database.CatalogStorage.FlushPendingCommits();
            pending++;
            throw new NotSupportedException("Injected grouped durability wait failure after the commit record.");
        };

        // Act
        if (scriptState)
        {
            (await Should.ThrowAsync<StorageOfflineException>(async () =>
                await database.Catalog.SaveScriptStateAsync(target, CancellationToken.None)))
                .CommitRecordWritten.ShouldBeTrue();
        }
        else
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                await session.ExecuteAsync("CREATE TABLE t_first (id INT NOT NULL)", cancellationToken: CancellationToken.None));
        }

        // Assert: every session and both file sets are fenced; a retry cannot reuse cached state.
        pending.ShouldBe(1);
        database.IsOffline.ShouldBeTrue();
        database.DataStorage.IsOffline.ShouldBeTrue();
        database.CatalogStorage.IsOffline.ShouldBeTrue();
        engine.OfflineDatabases.ShouldContain(database.Name);
        await Should.ThrowAsync<DatabaseOfflineException>(async () =>
            await session.ExecuteAsync("CREATE TABLE retry (id INT)", cancellationToken: CancellationToken.None));

        // Act / Assert: reopen recovers the actual catalog before accepting another DDL.
        var reopened = await engine.OpenDatabaseAsync("catalog-failure", CancellationToken.None);
        reopened.IsOffline.ShouldBeFalse();
        reopened.Catalog.DdlGeneration.ShouldBe(generation + (scriptState ? 0UL : 2UL));
        if (scriptState)
        {
            reopened.Catalog.ScriptState.ShouldNotBeNull().ContentHash.ShouldBe(target.ContentHash);
            await reopened.Catalog.SaveScriptStateAsync(new SqlCatalogScriptState(new string('c', 64), generation), CancellationToken.None);
            SqlCatalog.Open(reopened.CatalogStorage).ScriptState.ShouldNotBeNull().ContentHash.ShouldBe(new string('c', 64));
        }
        else
        {
            reopened.Catalog.TryGetTable("dbo", "t_first", out var first).ShouldBeTrue();
            first.ObjectId.ShouldBe(1UL);
            await using var next = await reopened.CreateSessionAsync(CancellationToken.None);
            await next.ExecuteAsync("CREATE TABLE t_second (id INT NOT NULL)", cancellationToken: CancellationToken.None);
            reopened.Catalog.TryGetTable("dbo", "t_second", out var second).ShouldBeTrue();
            second.ObjectId.ShouldBe(2UL);
            reopened.Catalog.DdlGeneration.ShouldBe(generation + 4);
        }
    }
}
