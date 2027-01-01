using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks the lifetime of a retirement record across physical reclamation and recovery.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlTableReclamationIntentTests
{
    /// <summary>
    /// A crash after the last durable free leaves one intent for recovery to complete.
    /// </summary>
    /// <param name="sql">The statement retiring a heap or abandoning a tree.</param>
    /// <param name="abandonTree">Whether duplicate keys cause the index build to fail.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Reopening after the last free completes the surviving intent once")]
    [InlineData("DROP TABLE t", false)]
    [InlineData("TRUNCATE TABLE t", false)]
    [InlineData("ALTER TABLE t ALTER COLUMN v TYPE BIGINT", false)]
    [InlineData("CREATE UNIQUE INDEX ix ON t(v)", true)]
    public async Task OpenDatabaseAsync_CrashAfterLastFree_ShouldCompleteIntentOnceAsync(string sql, bool abandonTree)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        var cut = new TaskCompletionSource<CrashCaptureSqlStorageStrategy>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong owner;
        await using (var engine = CreateEngine(storage))
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE t(v INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO t VALUES (1), (1)", cancellationToken: token);
            owner = database.Catalog.Tables.ShouldHaveSingleItem().ObjectId;
            long pin = database.TableReclamation.EnterStatement();
            try
            {
                if (abandonTree)
                {
                    ulong tree = 0;
                    database.Catalog.IndexBuildStarted += reserved => tree = reserved;
                    var failure = await SqlConstraintAssertions.ThrowAsync(async () =>
                        await session.ExecuteAsync(sql, cancellationToken: token));
                    failure.ConstraintName.ShouldBe("ix");
                    tree.ShouldBeGreaterThan(owner);
                    owner = tree;
                    database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(0);
                }
                else
                {
                    await session.ExecuteAsync(sql, cancellationToken: token);
                    database.DataStorage.GetOwnerPages(owner).ShouldNotBeEmpty();
                }
                AssertPending(database, owner);

                // Persist the final free before the worker can delete the intent.
                database.TableReclamation.AfterBatch = (retiring, freed) =>
                {
                    if (retiring == owner && freed > 0 && database.DataStorage.GetOwnerPageCount(owner) == 0 &&
                        database.DataStorage.GetOwnerIndexPageCount(owner) == 0)
                    {
                        database.DataStorage.EnsureCommitDurable(database.DataStorage.WriteAheadJournal.LastLsn);
                        cut.TrySetResult(storage.CaptureDurableImages());
                    }
                };
            }
            finally { database.TableReclamation.ExitStatement(pin); }

            await ReclamationWait.DrainReclamationAsync(database, token);
            await ReclamationWait.WaitDoneAsync(database, [owner], token);
        }

        // Act: hold a reader across open so discovery cannot finish the intent before inspection.
        var interrupted = await cut.Task.WaitAsync(token);
        using var events = new Assimalign.Cohesion.Testing.EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Informational);
        CrashCaptureSqlStorageStrategy completed;
        await using (var engine = CreateEngine(interrupted))
        {
            long pin = 0;
            engine.BeforeProvisioning = database => pin = database.TableReclamation.EnterStatement();
            var recovered = await engine.OpenDatabaseAsync("db", token);
            try
            {
                recovered.DataStorage.GetOwnerPages(owner).ShouldBeEmpty();
                recovered.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
                AssertPending(recovered, owner);
            }
            finally { recovered.TableReclamation.ExitStatement(pin); }
            await ReclamationWait.DrainReclamationAsync(recovered, token);
            await ReclamationWait.WaitDoneAsync(recovered, [owner], token);
            recovered.TableReclamation.ReclaimedPages.ShouldBe(0L);
            recovered.DataStorage.EnsureCommitDurable(recovered.DataStorage.WriteAheadJournal.LastLsn);
            completed = interrupted.CaptureDurableImages();
        }

        // Assert: even a second crash after the retirement commit cannot repeat completion.
        await using var restart = CreateEngine(completed);
        var reopened = await restart.OpenDatabaseAsync("db", token);
        reopened.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        SqlTestCatalog.HasIntent(reopened, owner).ShouldBeFalse();
        await ReclamationWait.DrainReclamationAsync(reopened, token);
        await ReclamationWait.WaitDoneAsync(reopened, [owner], token);
        events.Events.Where(item => item.EventId == 16 && Equals(item.Payload![0], restart.Name))
            .ShouldHaveSingleItem().Payload!.ShouldBe([restart.Name, "db", owner, 0L]);
    }

    /// <summary>
    /// A retirement fits alongside a small table definition without growing the catalog.
    /// </summary>
    /// <param name="sql">The statement retiring the table.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DROP and TRUNCATE store the intent in available catalog space")]
    [InlineData("DROP TABLE t")]
    [InlineData("TRUNCATE TABLE t")]
    public async Task ExecuteAsync_CatalogHasRoom_ShouldRetireWithoutAllocatingPageAsync(string sql)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("intent-space", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(v INT)", cancellationToken: token);
        ulong owner = database.Catalog.Tables.ShouldHaveSingleItem().ObjectId;
        var pages = SqlTestCatalog.Storage(database).PageManager;
        long before = pages.PageCount;
        long freeBefore = pages.FreePageCount;
        long pin = database.TableReclamation.EnterStatement();
        try
        {
            // Act
            await session.ExecuteAsync(sql, cancellationToken: token);

            // Assert
            AssertPending(database, owner);
            pages.PageCount.ShouldBe(before);
            pages.FreePageCount.ShouldBe(freeBefore);
        }
        finally { database.TableReclamation.ExitStatement(pin); }
    }

    private static SqlDatabaseEngine CreateEngine(CrashCaptureSqlStorageStrategy storage)
        => SqlDatabaseEngine.Create("intent-crash", new() { StorageStrategy = storage, Durability = storage.Durability });

    private static void AssertPending(SqlDatabase database, ulong owner)
    {
        database.Catalog.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
        using var intents = SqlTestCatalog.ScanIntents(SqlTestCatalog.Storage(database), owner);
        intents.MoveNext().ShouldBeTrue();
        intents.Current.Owner.ShouldBe(0UL);
        intents.Current.Kind.ShouldBe(SqlReclamationRecord.Kind);
        intents.MoveNext().ShouldBeFalse();
    }
}
