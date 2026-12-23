using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlTableReclamationTests
{
    /// <summary>
    /// A background removal leaves reservation confirmation to the reservation's owner.
    /// A public removal confirms its own commit and covers any pending reservation too.
    /// </summary>
    /// <param name="worker">Use the worker's exact intent token.</param>
    /// <param name="reserve">Leave a table reservation awaiting confirmation.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - CompleteTableReclamationAsync: only public completion confirms a pending reservation")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task CompleteTableReclamationAsync_EmptyOwner_ShouldPreserveReservationPolicyAsync(bool worker, bool reserve)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        using var storage = strategy.CreateStorage("db");
        var catalog = SqlTestCatalog.Open(storage);
        var id = new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int32));
        var table = await catalog.CreateTableAsync("dbo", "t", [id], cancellationToken: token);
        await catalog.DropTableAsync("dbo", "t", token);
        var intent = catalog.CaptureTableReclamations().ShouldHaveSingleItem().Intent;
        if (reserve)
        {
            await catalog.ReserveStatementTableAsync("dbo", "next", [id], null, [], null, null, ifNotExists: false, token);
        }
        int start = strategy.JournalFlushes("db");

        // Act
        if (worker) { await catalog.CompleteTableReclamationAsync(table.ObjectId, intent, token); }
        else { await catalog.CompleteTableReclamationAsync(table.ObjectId, token); }

        // Assert
        catalog.CaptureTableReclamations().ShouldBeEmpty();
        (strategy.JournalFlushes("db") - start).ShouldBe(worker ? 0 : 1);
        catalog.ConfirmReservation();
        (strategy.JournalFlushes("db") - start).ShouldBe(worker && !reserve ? 0 : 1);
    }

    /// <summary>
    /// Only a full batch paces reclamation with a journal sync. The short batch and
    /// the intent deletion rely on journal order.
    /// </summary>
    /// <param name="rows">Enough rows for one short batch or for several full batches and a short one.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - RunBatch: one journal sync per full batch and none for the tail or intent")]
    [InlineData(1)]
    [InlineData(265)]
    public async Task RunBatch_ReleasedPages_ShouldPaceOnlyFullBatchesAsync(int rows)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        await WithManualReclamationAsync(strategy, async engine =>
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE t(id INT, payload VARCHAR(2000))", cancellationToken: token);
            await FillAsync(session, "t", rows, token);
            var owner = TableId(database, "t");
            int pages = database.DataStorage.GetOwnerPages(owner).Count;
            int full = pages / SqlTableReclamation.BatchSize;
            if (rows == 1) { pages.ShouldBe(1); }
            else { full.ShouldBeGreaterThanOrEqualTo(2); }
            await session.ExecuteAsync("DROP TABLE t", cancellationToken: token);
            var reclamation = database.TableReclamation;
            var journal = database.DataStorage.WriteAheadJournal;
            int start = strategy.JournalFlushes("db");

            // Act and assert each pass separately so that two waits cannot hide a missed one.
            for (int pass = 1; pass <= full + 1; pass++)
            {
                long before = journal.LastLsn;
                reclamation.RunBatch(token);
                journal.LastLsn.ShouldBeGreaterThan(before);
                (strategy.JournalFlushes("db") - start).ShouldBe(Math.Min(full, pass));
                reclamation.ReclaimedPages.ShouldBe(Math.Min(pages, pass * SqlTableReclamation.BatchSize));
                SqlTestCatalog.HasIntent(database, owner).ShouldBe(pass <= full);
                if (pass <= full) { journal.DurableLsn.ShouldBe(journal.LastLsn); }
            }
            journal.DurableLsn.ShouldBeLessThan(journal.LastLsn);
            database.DataStorage.GetOwnerPages(owner).ShouldBeEmpty();
        }, token);
    }

    /// <summary>
    /// A pass counts short batches and the removals between them against the same journal limit.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - RunBatch: small owners share the pending journal limit")]
    public async Task RunBatch_ManyShortBatches_ShouldConfirmOnlyAtTheJournalLimitAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        await WithManualReclamationAsync(strategy, async engine =>
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            var storage = database.DataStorage;
            await using var session = await database.CreateSessionAsync(token);
            const int owners = 20;
            for (int i = 0; i < owners; i++)
            {
                await session.ExecuteAsync($"CREATE TABLE t{i}(id INT, payload VARCHAR(2000))", cancellationToken: token);
                await FillAsync(session, $"t{i}", 6, token);
                await session.ExecuteAsync($"DROP TABLE t{i}", cancellationToken: token);
            }
            database.Coordinator.Checkpoint(token);
            const long limit = 48 * 1024;
            storage.PendingCommitByteLimit = limit;
            long confirmed = storage.JournalLength;
            int flushes = strategy.JournalFlushes("db");
            int batches = 0, crossings = 0;
            database.TableReclamation.AfterBatch = (_, pages) =>
            {
                pages.ShouldBeInRange(1, SqlTableReclamation.BatchSize - 1);
                long length = storage.JournalLength;
                if (length - confirmed >= limit)
                {
                    confirmed = length;
                    flushes++;
                    crossings++;
                }
                strategy.JournalFlushes("db").ShouldBe(flushes);
                strategy.GetDurableImage("db").Journal.LongLength.ShouldBe(confirmed);
                (length - confirmed).ShouldBeLessThan(limit);
                batches++;
            };

            // Act
            database.TableReclamation.RunBatch(token);

            // Assert
            batches.ShouldBe(owners);
            crossings.ShouldBeInRange(2, owners - 1);
            strategy.JournalFlushes("db").ShouldBe(flushes);
            database.Catalog.CaptureTableReclamations().ShouldBeEmpty();
        }, token);
    }

    /// <summary>
    /// A subsequent insert takes the freed page. Its commit may cover the free before or after
    /// intent deletion. A power loss at either boundary must leave the page with the right owner.
    /// </summary>
    /// <param name="sync">Force each intermediate commit to disk.</param>
    /// <param name="reuseBeforeRemoval">Insert while the intent is still present.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - RunBatch: every journal prefix preserves the intent until the free and protects a reused page")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RunBatch_ReusedPage_ShouldRecoverEachPrefixAsync(bool sync, bool reuseBeforeRemoval)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        var images = new List<(CrashCaptureSqlStorageStrategy Files, bool Retained, bool Intent, bool Reused)>();
        ulong retired = 0;
        ulong recipient = 0;
        PageId page = default;
        await WithManualReclamationAsync(strategy, async engine =>
        {
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO t VALUES (42)", cancellationToken: token);
            await session.ExecuteAsync("CREATE TABLE recipient(id INT)", cancellationToken: token);
            retired = TableId(database, "t");
            recipient = TableId(database, "recipient");
            var storage = database.DataStorage;
            page = storage.GetOwnerPages(retired).ShouldHaveSingleItem();
            storage.GetOwnerPages(recipient).ShouldBeEmpty();
            await session.ExecuteAsync("DROP TABLE t", cancellationToken: token);
            var journal = storage.WriteAheadJournal;
            long dropped = journal.DurableLsn;
            async Task ReuseAsync()
            {
                if (!sync) { journal.DurableLsn.ShouldBe(dropped); }
                await session.ExecuteAsync("INSERT INTO recipient VALUES (99)", cancellationToken: token);
                storage.GetOwnerPages(recipient).ShouldBe([page]);
                images.Add((strategy.CaptureDurableImages(), false, reuseBeforeRemoval, true));
            }

            // Act: stop after each commit, including the case where a lost deletion leaves
            // recovery to finish an intent whose page already belongs to someone else.
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(token);
            database.TableReclamation.AfterBatch = (owner, count) =>
            {
                owner.ShouldBe(retired);
                count.ShouldBe(1);
                if (sync) { storage.EnsureCommitDurable(journal.LastLsn); }
                images.Add((strategy.CaptureDurableImages(), !sync, true, false));
                if (reuseBeforeRemoval) { interrupt.Cancel(); }
            };
            if (reuseBeforeRemoval)
            {
                Should.Throw<OperationCanceledException>(() => database.TableReclamation.RunBatch(interrupt.Token));
                database.TableReclamation.AfterBatch = null;
                await ReuseAsync();
            }
            database.TableReclamation.RunBatch(token);
            SqlTestCatalog.HasIntent(database, retired).ShouldBeFalse();
            if (sync) { storage.EnsureCommitDurable(journal.LastLsn); }
            images.Add((strategy.CaptureDurableImages(), !sync && !reuseBeforeRemoval, !sync, reuseBeforeRemoval));
            if (!reuseBeforeRemoval) { await ReuseAsync(); }
        }, token);

        // Assert: first inspect the exact prefix, then let the worker finish whatever remains.
        images.Count.ShouldBe(3);
        foreach (var image in images)
        {
            await WithManualReclamationAsync(image.Files, async engine =>
            {
                var database = await engine.OpenDatabaseAsync("db", token);
                var storage = database.DataStorage;
                SqlTestCatalog.IntentCount(database, retired).ShouldBe(image.Intent ? 1 : 0);
                storage.GetOwnerPages(retired).ShouldBe(image.Retained ? [page] : Array.Empty<PageId>());
                storage.FreeSpaceMap.IsAllocated(page).ShouldBe(image.Retained || image.Reused);
                database.TableReclamation.RunBatch(token);
                database.TableReclamation.ReclaimedPages.ShouldBe(image.Retained ? 1L : 0L);
                storage.GetOwnerPages(retired).ShouldBeEmpty();
                SqlTestCatalog.IntentCount(database, retired).ShouldBe(0);
                storage.FreeSpaceMap.IsAllocated(page).ShouldBe(image.Reused);
                storage.GetOwnerPages(recipient).ShouldBe(image.Reused ? [page] : Array.Empty<PageId>());
                await using var session = await database.CreateSessionAsync(token);
                (await CountAsync(session, "recipient WHERE id = 99", token)).ShouldBe(image.Reused ? 1L : 0L);
                AssertPageAccounting(database, retired);
            }, token);
        }
    }

    private static async Task WithManualReclamationAsync(CrashCaptureSqlStorageStrategy strategy,
        Func<SqlDatabaseEngine, Task> run, CancellationToken token)
    {
        using var release = new ManualResetEventSlim();
        await using var engine = SqlDatabaseEngine.Create("manual-reclamation", new()
        {
            StorageStrategy = strategy,
            Durability = strategy.Durability,
            CheckpointJournalSize = 0,
            CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1),
            PageWriteBackInterval = TimeSpan.FromHours(1)
        });
        var purge = engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
        purge.BeforeDatabase = _ => release.Wait(token);
        try { await run(engine); }
        finally
        {
            purge.BeforeDatabase = null;
            release.Set();
        }
    }
}
