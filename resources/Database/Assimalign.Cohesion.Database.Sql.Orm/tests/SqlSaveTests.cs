using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlSaveTests : IAsyncLifetime
{
    private SqlTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should insert a new entity with all of its values in one request")]
    public async Task SaveChangesAsync_AddedEntity_InsertsIt()
    {
        await using ShopContext shop = CreateShop();
        shop.Customers.Add(new CustomerEntity
        {
            Id = new CustomerId(7),
            Name = "Edsger",
            Email = "EDSGER@example.org",
            Home = new Address("7 Path", "Nuenen"),
            Level = CustomerLevel.Silver
        });

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(1);
        _database.Statements.ShouldBe(["""
            INSERT INTO "Customer" ("Id", "Name", "Email", "HomeStreet", "HomeCity", "Level", "ReferrerId") VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6)
            """]);
        (await _database.ExecuteAsync("""SELECT * FROM "Customer" WHERE "Id" = 7""")).ShouldBe(["7, Edsger, edsger@example.org, 7 Path, Nuenen, Silver, NULL, NULL, NULL"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should insert many new entities in a few requests")]
    public async Task SaveChangesAsync_ManyAddedEntities_InsertsThemTogether()
    {
        await using ShopContext shop = CreateShop();
        for (int id = 1_001; id <= 2_201; id++)
        {
            shop.Customers.Add(new CustomerEntity { Id = new CustomerId(id), Name = $"Customer {id}", Email = $"{id}@example.org", Orders = [new OrderEntity { Id = id }] });
        }

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(2_402);
        _database.Statements.Select(statement => (statement.Split(" (")[0], statement.Count(character => character == '(') - 1)).ShouldBe(
        [
            ("BEGIN", -1),
            ("INSERT INTO \"Customer\"", 500), ("INSERT INTO \"Customer\"", 500), ("INSERT INTO \"Customer\"", 201),
            ("INSERT INTO \"Order\"", 500), ("INSERT INTO \"Order\"", 500), ("INSERT INTO \"Order\"", 201),
            ("COMMIT", -1)
        ]);
        (await _database.ExecuteAsync("""
            SELECT COUNT(*), MIN(c."Name"), SUM(o."Id") FROM "Customer" AS c JOIN "Order" AS o ON o."CustomerId" = c."Id" WHERE c."Id" > 1000
            """)).ShouldBe(["1201, Customer 1001, 1922801"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should only write the values that changed")]
    public async Task SaveChangesAsync_ChangedEntity_WritesTheChangedValues()
    {
        await using ShopContext shop = CreateShop();
        CustomerEntity ada = (await shop.Customers.FindAsync([new CustomerId(1)]))!;
        ada.Name = "Augusta";
        ada.Home = null;
        ada.Email = "ada@example.org";
        _database.Statements.Clear();

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(1);
        _database.Statements.ShouldBe(["""UPDATE "Customer" SET "Name" = @p0, "HomeStreet" = @p1, "HomeCity" = @p2 WHERE "Id" = @p3"""]);
        (await _database.ExecuteAsync("""SELECT * FROM "Customer" WHERE "Id" = 1"""))
            .ShouldBe(["1, Augusta, ada@example.org, NULL, NULL, Gold, NULL, Wrote the first program., 36"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete a removed entity and forget it")]
    public async Task SaveChangesAsync_RemovedEntity_DeletesIt()
    {
        await using ShopContext shop = CreateShop();
        OrderEntity order = (await shop.Orders.FindAsync([13]))!;
        shop.Orders.Remove(order);
        _database.Statements.Clear();

        int count = await shop.SaveChangesAsync();

        count.ShouldBe(1);
        _database.Statements.ShouldBe(["""DELETE FROM "Order" WHERE "Id" = @p0"""]);
        (await shop.Orders.FindAsync([13])).ShouldBeNull();
        _database.Statements.Count.ShouldBe(2, "the context asks the database again");
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should save a graph in an order that the foreign keys allow")]
    public async Task SaveChangesAsync_NewGraph_InsertsPrincipalsFirst()
    {
        await using ShopContext shop = CreateShop();
        ProductEntity ink = new() { Sku = "INK", Name = "Ink", Weight = 0.2, Labels = ["black"], Topics = [new TopicEntity { Id = 9, Name = "Drawing" }] };
        shop.Customers.Add(new CustomerEntity
        {
            Id = new CustomerId(8),
            Name = "Donald",
            Orders = [new OrderEntity { Id = 30, Total = 3.5m, Lines = [new OrderLineEntity(null, 1, 5, "", ink), new OrderLineEntity(null, 2, 1, "PEN", null)] }]
        });

        (await shop.SaveChangesAsync()).ShouldBe(6);

        _database.Statements.Select(statement => statement.Split(" (")[0]).ShouldBe(["BEGIN", "INSERT INTO \"Customer\"", "INSERT INTO \"Order\"",
            "INSERT INTO \"Product\"", "INSERT INTO \"OrderLine\"", "INSERT INTO \"Topic\"", "INSERT INTO \"ProductTopic\"", "COMMIT"]);
        (await _database.ExecuteAsync("""SELECT * FROM "OrderLine" WHERE "OrderId" = 30 ORDER BY "Number" """)).ShouldBe(["30, 1, 5, INK", "30, 2, 1, PEN"]);
        (await _database.ExecuteAsync("""SELECT * FROM "ProductTopic" WHERE "ProductsSku" = 'INK'""")).ShouldBe(["INK, 9"]);
    }

    private ShopContext CreateShop() => new(_database.Client);
}
