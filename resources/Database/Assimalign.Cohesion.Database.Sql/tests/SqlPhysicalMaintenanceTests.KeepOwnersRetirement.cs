using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - DROP TABLE and DROP COLUMN retire alternate tree owners")]
    [InlineData("table")]
    [InlineData("column")]
    public async Task ExecuteAsync_AlternateOwnerDdlRetirement_ShouldReclaimTreePages(string kind)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("CREATE TABLE rewrite (v BIGINT NOT NULL)", cancellationToken: guard.Token);
        await writer.ExecuteAsync("CREATE TABLE items (v INT, w INT)", cancellationToken: guard.Token);
        SeedRaw(database, [7, 8], 256);
        await writer.ExecuteAsync("CREATE INDEX ix_w ON items(w) WHERE v > 0", cancellationToken: guard.Token);
        var registration = database.IndexManager.ExportRegistrations().Single();
        ulong owner = database.IndexManager.PageOwner(registration);
        owner.ShouldNotBe(Table(database).ObjectId);
        IndexOwnerPages(database, owner).ShouldBeGreaterThan(0);
        await ReclamationWait.DrainReclamationAsync(database, guard.Token);

        // Act
        await writer.ExecuteAsync(kind switch
        {
            "table" => "DROP TABLE items",
            _ => "ALTER TABLE items DROP COLUMN v",
        }, cancellationToken: guard.Token);
        await ReclamationWait.DrainReclamationAsync(database, guard.Token);

        // Assert
        IndexOwnerPages(database, owner).ShouldBe(0);
        database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        database.IndexManager.ExportRegistrations().ShouldBeEmpty();
        await using var reopened = await Builder(storage.CaptureDurableImages()).BuildAsync(guard.Token);
        var current = await reopened.OpenDatabaseAsync("typed", guard.Token);
        current.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        if (kind == "column")
        {
            await using var reader = await current.CreateSessionAsync(guard.Token);
            (await RowsAsync(reader, "SELECT COUNT(*) FROM items WHERE w=8", guard.Token)).Single()[0].ShouldBe(256L);
        }
        else { current.Catalog.TryGetTable("dbo", "items", out _).ShouldBeFalse(); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DROP SCHEMA CASCADE retires alternate owners in its namespace")]
    public async Task ExecuteAsync_AlternateOwnerDropSchema_ShouldReclaimTreePages()
    {
        // Arrange an ordinary index with its own physical owner in an ad-hoc namespace.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = await Builder(storage).BuildAsync(guard.Token);
        var database = await engine.CreateDatabaseAsync("typed", guard.Token);
        await using var writer = await database.CreateSessionAsync(guard.Token);
        await writer.ExecuteAsync("CREATE SCHEMA retirement", cancellationToken: guard.Token);
        await writer.ExecuteAsync("CREATE TABLE retirement.items(v INTEGER)", cancellationToken: guard.Token);
        database.Catalog.TryGetTable("retirement", "items", out var table).ShouldBeTrue();
        await writer.ExecuteAsync("CREATE INDEX ix_v ON retirement.items(v)", cancellationToken: guard.Token);
        ulong owner = database.IndexManager.PageOwner(database.IndexManager.ExportRegistrations().Single());
        owner.ShouldNotBe(table.ObjectId);
        IndexOwnerPages(database, owner).ShouldBeGreaterThan(0);

        // Act
        await writer.ExecuteAsync("DROP SCHEMA retirement CASCADE", cancellationToken: guard.Token);
        await ReclamationWait.DrainReclamationAsync(database, guard.Token);

        // Assert
        IndexOwnerPages(database, owner).ShouldBe(0);
        database.IndexManager.ExportRegistrations().ShouldBeEmpty();
        database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
        await using var reopened = await Builder(storage.CaptureDurableImages()).BuildAsync(guard.Token);
        var current = await reopened.OpenDatabaseAsync("typed", guard.Token);
        current.Catalog.TryGetTable("retirement", "items", out _).ShouldBeFalse();
        current.Catalog.GetIndexRegistrations().ShouldBeEmpty();
    }
}
