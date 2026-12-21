using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    private static long IndexOwnerPages(SqlDatabase database, ulong owner)
    {
        long count = 0;
        for (long page = 1; page < database.DataStorage.PageManager.PageCount; page++)
        {
            if (!database.DataStorage.FreeSpaceMap.IsAllocated((PageId)page)) { continue; }
            // The purge worker reclaims retired objects in the background, so a page can be freed between
            // the allocation check and the read. A freed page belongs to no owner, so it is skipped.
            StoragePageHandle handle;
            try { handle = database.DataStorage.PageManager.GetPage((PageId)page); }
            catch (StorageIOException) when (!database.DataStorage.FreeSpaceMap.IsAllocated((PageId)page)) { continue; }
            using (handle) { if (handle.Page.Type == PageType.Index && handle.Page.OwnerId == owner) { count++; } }
        }
        return count;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Index ownership: later per-step DROP INDEX and TRUNCATE retire the separate tree owner")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_KeptTreeLaterRetirement_ShouldReclaimSeparateOwner(bool truncate)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token,
            "CREATE TABLE rewrite (v BIGINT NOT NULL)", "CREATE TABLE items (v INT, w INT)");
        SeedRaw(database, [7, 8], 128);
        await ExecuteOwnedDdlAsync(database, guard.Token, "CREATE INDEX ix_v ON items(v)");
        var registration = database.IndexManager.ExportRegistrations().Single();
        ulong treeOwner = database.IndexManager.PageOwner(registration);
        treeOwner.ShouldNotBe(Table(database).ObjectId);
        await ReclamationWait.DrainReclamationAsync(database, guard.Token);
        long reclaimed = database.TableReclamation.ReclaimedPages;

        // Act
        if (truncate)
        {
            await using var writer = await database.CreateSessionAsync(guard.Token);
            await writer.ExecuteAsync("TRUNCATE items", cancellationToken: guard.Token);
        }
        else { await ExecuteOwnedDdlAsync(database, guard.Token, "DROP INDEX ix_v ON items"); }
        await ReclamationWait.DrainReclamationAsync(database, guard.Token);

        // Assert
        database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(reclaimed);
        database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        await using var reopened = await Builder(storage.CaptureDurableImages()).BuildAsync(guard.Token);
        var current = await reopened.OpenDatabaseAsync("typed", guard.Token);
        await using var reader = await current.CreateSessionAsync(guard.Token);
        (await RowsAsync(reader, "SELECT COUNT(*) FROM items", guard.Token)).Single()[0].ShouldBe(truncate ? 0L : 128L);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Index ownership: unique writes retain logical key locks without taking physical-owner key locks")]
    public async Task ExecuteAsync_KeptUniqueTree_ShouldLockOnlyLogicalKeys()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = await Builder(new CrashCaptureSqlStorageStrategy()).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await ExecuteOwnedDdlAsync(database, guard.Token,
            "CREATE TABLE rewrite (v BIGINT NOT NULL)", "CREATE TABLE items (v INT, w INT)",
            "CREATE UNIQUE INDEX uq ON items(v)");
        var registration = database.IndexManager.ExportRegistrations().Single();
        ulong physical = database.IndexManager.PageOwner(registration);
        ulong logical = Table(database).ObjectId;
        physical.ShouldNotBe(logical);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await using var transaction = await writer.BeginTransactionAsync(guard.Token);
        var probe = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, guard.Token);
        try
        {
            // Act
            await writer.ExecuteAsync("INSERT INTO items VALUES(8,1)", cancellationToken: guard.Token);
            ulong hash = IndexKey.From(new DatabaseKeyWriter().AppendInt32(8)).Hash();

            // Assert
            database.Coordinator.LockManager.TryAcquire(probe.Sequence, LockResource.Entry(logical, hash), LockMode.Exclusive).ShouldBeFalse();
            database.Coordinator.LockManager.TryAcquire(probe.Sequence, LockResource.Entry(physical, hash), LockMode.Exclusive).ShouldBeTrue();
        }
        finally { await database.Coordinator.RollbackAsync(probe, CancellationToken.None); }
    }
}
