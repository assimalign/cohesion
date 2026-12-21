using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed class SqlProvisioningCollisionTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - B2: ad-hoc CREATE IF NOT EXISTS retains its ordinary no-op behavior")]
    public async Task ExecuteAsync_AdhocCreateIfNotExists_ShouldPreserveExistingObjects()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("collisions", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE orders (id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX ix_orders_id ON orders (id)", cancellationToken: CancellationToken.None);
        ulong generation = database.Catalog.DdlGeneration;

        // Act
        await session.ExecuteAsync("CREATE TABLE IF NOT EXISTS orders (id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX IF NOT EXISTS ix_orders_id ON orders (id)", cancellationToken: CancellationToken.None);

        // Assert
        database.Catalog.DdlGeneration.ShouldBe(generation);
        database.Catalog.TryGetTable("dbo", "orders", out var table).ShouldBeTrue();
        database.Catalog.TryGetIndex(table.ObjectId, "ix_orders_id", out _).ShouldBeTrue();
    }

    private static SqlDatabaseEngine CreateEngine()
    {
        var builder = SqlDatabaseEngine.CreateBuilder("provisioning-collisions");
        builder.Options.StorageStrategy = new CrashCaptureSqlStorageStrategy();
        return builder.Build();
    }
}
