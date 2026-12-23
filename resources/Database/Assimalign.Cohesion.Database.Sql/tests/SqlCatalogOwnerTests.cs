using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Page owners carried by catalog records must never redirect reclamation at reserved pages.
/// </summary>
public sealed class SqlCatalogOwnerTests
{
    /// <summary>
    /// The initial page can be reclaimed once the catalog has moved elsewhere.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Open: An established catalog loads after the last slot leaves page one")]
    public async Task OpenDatabaseAsync_InitialPageFreed_ShouldFollowCatalogOwnerAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("seed", new() { StorageStrategy = strategy }))
        {
            await engine.CreateDatabaseAsync("db", token);
        }
        strategy = strategy.CaptureDurableImages();
        var first = (PageId)1L;
        var records = new List<(int Slot, byte[] Payload)>();
        using (var storage = SqlTestCatalog.OpenStorage(strategy, "db"))
        {
            using (var scan = SqlTestCatalog.Scan(storage))
            {
                while (scan.MoveNext())
                {
                    scan.Current.PageId.ShouldBe(first);
                    records.Add((scan.Current.SlotIndex, scan.Current.Data.ToArray()));
                }
            }
            records.ShouldNotBeEmpty();
            using var transaction = storage.BeginTransaction();
            foreach (var (slot, _) in records) { SqlTestCatalog.Delete(storage, transaction, first, slot); }
            foreach (var (_, payload) in records)
            {
                SqlTestCatalog.Insert(storage, transaction, payload).PageId.ShouldNotBe(first);
            }
            transaction.Commit();
            storage.FreeSpaceMap.IsAllocated(first).ShouldBeFalse();
        }

        // Act
        await using var restarted = SqlDatabaseEngine.Create("restart", new() { StorageStrategy = strategy.CaptureDurableImages() });
        var database = await restarted.OpenDatabaseAsync("db", token);

        // Assert
        database.DataStorage.GetOwnerPages(SqlStorage.CatalogOwner).ShouldHaveSingleItem().ShouldNotBe(first);
        database.Catalog.Namespaces.ShouldHaveSingleItem().Name.ShouldBe("dbo");
        await using var session = await database.CreateSessionAsync(token);
        (await session.ExecuteAsync("CREATE TABLE items (id INT)", cancellationToken: token)).Diagnostics.ShouldBeEmpty();
    }

    /// <summary>
    /// Changes only the registered tree owner. The root still belongs to the real tree.
    /// </summary>
    /// <param name="checkpoint">Checks a clean open or one that needs journal replay.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: a mismatched index owner identifies the root without writing")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_MismatchedRegistration_ShouldRefuseWithoutChangingFilesAsync(bool checkpoint)
    {
        // Arrange
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("seed", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        (await session.ExecuteAsync("CREATE TABLE items(id INT PRIMARY KEY)", cancellationToken: token)).Diagnostics.ShouldBeEmpty();
        var tree = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem();
        var root = (PageId)tree.RootPageId;
        var owner = database.Catalog.PhysicalIndexOwner(tree);
        using (var page = database.DataStorage.PageManager.GetPage(root)) { page.Page.OwnerId.ShouldBe(owner); }
        (PageId PageId, int SlotIndex) location;
        byte[] payload;
        using (var records = SqlTestCatalog.Scan(database))
        {
            do { records.MoveNext().ShouldBeTrue(); } while (records.Current.Kind != 3);
            location = (records.Current.PageId, records.Current.SlotIndex);
            payload = records.Current.Data.ToArray();
        }
        byte[] expected = new DatabaseKeyWriter().AppendInt64((long)owner).ToArray();
        payload.AsSpan().EndsWith(expected).ShouldBeTrue();
        byte[] replacement = new DatabaseKeyWriter().AppendInt64((long)owner + 1000).ToArray();
        replacement.CopyTo(payload, payload.Length - expected.Length);
        SqlTestCatalog.Update(database.DataStorage, location.PageId, location.SlotIndex, payload);
        if (checkpoint) { database.Coordinator.Checkpoint(token); }
        var image = strategy.CaptureDurableImages();
        var before = image.GetDurableImage("db");
        int writes = 0;
        image.WriteStarting = () => ++writes;
        await using var reader = SqlDatabaseEngine.Create("reader", new() { StorageStrategy = image });

        // Act
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(async () => await reader.OpenDatabaseAsync("db", token));

        // Assert
        var damage = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        damage.PageId.ShouldBe(root);
        damage.Message.ShouldBe(ErrorMessages.IndexShapeInvalid);
        reader.TryGetDatabase("db", out _).ShouldBeFalse();
        writes.ShouldBe(0);
        var after = image.GetDurableImage("db");
        after.Data.ShouldBe(before.Data);
        after.Journal.ShouldBe(before.Journal);
        after.Backup.ShouldBe(before.Backup);
    }

    /// <summary>
    /// Checks both reserved values at each persisted owner field, including the allocator.
    /// </summary>
    /// <param name="kind">The record to damage.</param>
    /// <param name="physical">Changes the tree owner rather than its table reference.</param>
    /// <param name="value">The reserved identity in the signed tuple encoding.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: A reserved owner in a catalog record refuses recovery without writing")]
    [InlineData(1, false, 0L)]
    [InlineData(1, false, -1L)]
    [InlineData(2, false, 0L)]
    [InlineData(2, false, -1L)]
    [InlineData(3, false, 0L)]
    [InlineData(3, false, -1L)]
    [InlineData(3, true, 0L)]
    [InlineData(3, true, -1L)]
    [InlineData(5, false, 0L)]
    [InlineData(5, false, -1L)]
    [InlineData(14, false, 0L)]
    [InlineData(14, false, -1L)]
    public async Task OpenDatabaseAsync_ReservedPageOwner_ShouldRefuseBeforeReplayAsync(int kind, bool physical, long value)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("owners", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        (await session.ExecuteAsync("CREATE TABLE items(id INT PRIMARY KEY)", cancellationToken: token)).Diagnostics.ShouldBeEmpty();
        (PageId PageId, int SlotIndex) location;
        if (kind == SqlReclamationRecord.Kind)
        {
            location = SqlTestCatalog.Insert(database.DataStorage, SqlReclamationRecord.Encode(unchecked((ulong)value), "dbo", "retired"));
        }
        else
        {
            byte[] payload;
            using (var records = SqlTestCatalog.Scan(database))
            {
                do { records.MoveNext().ShouldBeTrue(); } while (records.Current.Kind != kind);
                location = (records.Current.PageId, records.Current.SlotIndex);
                payload = records.Current.Data.ToArray();
            }
            byte[] field = new DatabaseKeyWriter().AppendInt64(value).ToArray();
            int offset = physical ? payload.Length - field.Length :
                new DatabaseKeyWriter().AppendInt32(kind).ToArray().Length + (kind == 3 ? field.Length : 0);
            field.CopyTo(payload, offset);
            SqlTestCatalog.Update(database.DataStorage, location.PageId, location.SlotIndex, payload);
        }
        var image = strategy.CaptureDurableImages();
        var before = image.GetDurableImage("db");
        await using var reopened = SqlDatabaseEngine.Create("reader", new() { StorageStrategy = image });

        // Act
        var failure = await Should.ThrowAsync<DatabaseCorruptionException>(async () => await reopened.OpenDatabaseAsync("db", token));

        // Assert
        var damage = StorageCorruptionException.Find(failure).ShouldNotBeNull();
        damage.PageId.ShouldBe(location.PageId);
        damage.SlotIndex.ShouldBe(location.SlotIndex);
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06059");
        reopened.TryGetDatabase("db", out _).ShouldBeFalse();
        var after = image.GetDurableImage("db");
        after.Data.ShouldBe(before.Data);
        after.Journal.ShouldBe(before.Journal);
        after.Backup.ShouldBe(before.Backup);
    }
}
