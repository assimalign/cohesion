using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class SqlSaveRelationshipTests : SaveRelationshipTests<SaveFixture>
{
    private const string pairs = """SELECT * FROM "ProductTopic" ORDER BY "ProductsSku", "TopicsId" """;

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should insert all new pairs of a many-to-many relationship with one request")]
    public async Task SaveChangesAsync_NewPairs_InsertsThemTogether()
    {
        await using ShopContext shop = Data.CreateShop();
        TopicEntity empty = (await shop.Topics.Where(t => t.Id == 3).Include(t => t.Products).FirstOrDefaultAsync())!;
        empty.Products!.AddRange(await shop.Products.Where(p => p.Sku != "BOOK").OrderBy(p => p.Sku).ToListAsync());
        Data.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1, "only the list of the topic changed");

        Data.Statements.ShouldBe(["""INSERT INTO "ProductTopic" ("ProductsSku", "TopicsId") VALUES (@p0, @p1), (@p2, @p3)"""]);
        (await Data.Database.ExecuteAsync(pairs)).ShouldBe(["BOOK, 1", "BOOK, 2", "MUG, 3", "PEN, 2", "PEN, 3"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should delete the pairs of a removed entity that were never loaded")]
    public async Task SaveChangesAsync_RemovedEntityWithPairs_DeletesThemFirst()
    {
        await using ShopContext shop = Data.CreateShop();
        TopicEntity reading = (await shop.Topics.FindAsync([1]))!;
        ProductEntity pen = (await shop.Products.Where(p => p.Sku == "PEN").Include(p => p.Topics).FirstOrDefaultAsync())!;
        shop.Topics.Remove(reading);
        shop.Topics.Remove(pen.Topics!.Single());

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await Data.Database.ExecuteAsync(pairs)).ShouldBeEmpty();
        pen.Topics!.ShouldBeEmpty("a removed entity leaves the lists");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should refuse new rows that wait for each other")]
    public async Task SaveChangesAsync_CircleOfNewRows_Throws()
    {
        await using ShopContext shop = Data.CreateShop();
        CustomerEntity first = new() { Id = new CustomerId(30), Name = "First" };
        CustomerEntity second = new() { Id = new CustomerId(31), Name = "Second", Referrer = first };
        first.Referrer = second;
        shop.Customers.Add(first);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            "These new or changed rows wait for each other, so none of them can go first: CustomerEntity. Set one of the relationships in a second save.");

        Data.Statements.ShouldBeEmpty();
        first.Referrer = null;
        shop.Customers.Add(second);
        (await shop.SaveChangesAsync()).ShouldBe(2);
        first.Referrer = second;
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await Data.Database.ExecuteAsync("""SELECT "Id", "ReferrerId" FROM "Customer" WHERE "Id" >= 30 ORDER BY "Id" """)).ShouldBe(["30, 31", "31, 30"]);
    }
}
