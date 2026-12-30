using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentSaveTests : IAsyncLifetime
{
    private DocumentTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await DocumentTestDatabase.CreateAsync(ShopContext.Documents);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should insert a document that has only the fields with a value")]
    public async Task SaveChangesAsync_AddedEntity_LeavesOutWhatHasNoValue()
    {
        await using ShopContext shop = CreateShop();
        shop.Customers.Add(new CustomerEntity { Id = new CustomerId(7), Name = "Edsger", Home = new Address("7 Path", null), Level = CustomerLevel.Silver });

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""INSERT INTO "customers" (KEY k, VALUE v) SELECT s[0] AS k, s[1] AS v FROM @p0 AS s"""]);
        (await ReadAsync("customers", "7")).ShouldBe("""{"id":7,"name":"Edsger","home":{"street":"7 Path"},"level":1}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should only write the fields that changed, and keep the ones that the model does not have")]
    public async Task SaveChangesAsync_ChangedEntity_WritesTheChangedFields()
    {
        await _database.StoreAsync("""
            { "customers": { "1": { "id": 1, "name": "Ada", "vip": true, "email": "ada@example.org", "home": { "street": "1 Main St", "city": "London", "floor": 3 }, "level": 2 } } }
            """);
        await using ShopContext shop = CreateShop();
        CustomerEntity ada = (await shop.Customers.FindAsync([new CustomerId(1)]))!;
        ada.Name = "Augusta";
        ada.Email = null;
        ada.Home = new Address("1 Main St", "Paris");
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""
            MERGE INTO "customers" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN UPDATE SET t."name" = s[1], t."email" = MISSING, t."home"."city" = s[2]
            """]);
        (await ReadAsync("customers", "1")).ShouldBe("""{"id":1,"name":"Augusta","vip":true,"home":{"street":"1 Main St","city":"Paris","floor":3},"level":2}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should delete the document of a removed entity, and forget the entity")]
    public async Task SaveChangesAsync_RemovedEntity_DeletesIt()
    {
        await using ShopContext shop = CreateShop();
        shop.Orders.Remove((await shop.Orders.FindAsync([13]))!);
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""MERGE INTO "orders" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN DELETE"""]);
        (await shop.Orders.FindAsync([13])).ShouldBeNull();
        _database.Statements.Count.ShouldBe(2, "the context asks the database again");
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should write an object as a whole when it gets its first value or loses its last one")]
    [InlineData(null, "3 Rd", null, """t."home" = s[1]""", """{"street":"3 Rd"}""")]
    [InlineData("null", "3 Rd", "Paris", """t."home" = s[1]""", """{"street":"3 Rd","city":"Paris"}""")]
    [InlineData("""{"city":null}""", "3 Rd", null, """t."home" = s[1]""", """{"street":"3 Rd"}""")]
    [InlineData("""{"street":"3 Rd"}""", "3 Rd", "Paris", """t."home"."city" = s[1]""", """{"street":"3 Rd","city":"Paris"}""")]
    [InlineData("""{"street":"3 Rd","city":"Paris"}""", "3 Rd", null, """t."home"."city" = MISSING""", """{"street":"3 Rd"}""")]
    [InlineData("""{"street":"3 Rd","city":"Paris"}""", null, null, """t."home" = MISSING""", null)]
    public async Task SaveChangesAsync_ChangedObject_WritesItWithoutEmptyParts(string? stored, string? street, string? city, string set, string? expected)
    {
        await _database.StoreAsync($$"""{ "customers": { "4": {{CreateDocument(stored)}} } }""");
        await using ShopContext shop = CreateShop();
        (await shop.Customers.FindAsync([new CustomerId(4)]))!.Home = street is null ? null : new Address(street, city);
        _database.Statements.Clear();

        await shop.SaveChangesAsync();

        _database.Statements.ShouldHaveSingleItem().ShouldEndWith($"UPDATE SET {set}");
        (await ReadAsync("customers", "4")).ShouldBe(CreateDocument(expected));

        static string CreateDocument(string? home) => $$"""{"id":4,"name":"Alan","level":0{{(home is null ? "" : $",\"home\":{home}")}}}""";
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should replace the objects of an entity that was not loaded, because the document can have null there")]
    public async Task SaveChangesAsync_UpdatedEntity_ReplacesItsObjects()
    {
        await _database.StoreAsync("""{ "customers": { "4": { "id": 4, "name": "Alan", "vip": true, "home": null, "level": 0 } } }""");
        await using ShopContext shop = CreateShop();
        shop.Customers.Update(new CustomerEntity { Id = new CustomerId(4), Name = "Alan", Home = new Address("3 Rd", null) });

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldHaveSingleItem().ShouldEndWith("UPDATE SET t.\"name\" = s[1], t.\"email\" = MISSING, t.\"home\" = s[2], t.\"level\" = s[3]");
        (await ReadAsync("customers", "4")).ShouldBe("""{"id":4,"name":"Alan","vip":true,"home":{"street":"3 Rd"},"level":0}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should keep a reference in an object when an entity that was not loaded says nothing about it")]
    public async Task SaveChangesAsync_UpdatedEntityWithReferenceInObject_KeepsTheReference()
    {
        await _database.StoreAsync("""{ "blogs": {}, "readers": { "1": { "id": 1, "info": { "givenName": "Ada", "blogId": "00000000-0000-0000-0000-000000000001" } } } }""");
        await using ReaderContext context = new(_database.Client);
        context.Set<ReaderEntity>().Update(new ReaderEntity(1, new UserInfo(null, "Byron"), Blog: null));

        await context.SaveChangesAsync();

        _database.Statements.ShouldHaveSingleItem().ShouldEndWith("UPDATE SET t.\"info\".\"givenName\" = MISSING, t.\"info\".\"surname\" = s[1]");
        (await ReadAsync("readers", "1")).ShouldBe("""{"id":1,"info":{"blogId":"00000000-0000-0000-0000-000000000001","surname":"Byron"}}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should divide many documents over requests")]
    public async Task SaveChangesAsync_ManyEntities_DividesThem()
    {
        await using ShopContext shop = CreateShop();
        for (int id = 1_001; id <= 3_201; id++)
        {
            shop.Customers.Add(new CustomerEntity { Id = new CustomerId(id), Name = $"Customer {id}", Orders = [new OrderEntity { Id = id }] });
        }

        (await shop.SaveChangesAsync()).ShouldBe(4_402);

        _database.Statements.Select(statement => statement.Split(" (")[0]).ShouldBe(["BEGIN",
            .. Enumerable.Repeat("INSERT INTO \"customers\"", 3), .. Enumerable.Repeat("INSERT INTO \"orders\"", 3), "COMMIT"]);
        (await _database.ExecuteAsync("SELECT RAW COUNT(*) FROM orders AS o JOIN customers AS c ON META(c).id = o.customerId WHERE c.id = o.id")).ShouldBe(["2201"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should divide large documents over requests")]
    public async Task SaveChangesAsync_LargeEntities_DividesThem()
    {
        await using ShopContext shop = CreateShop();
        for (int id = 11; id <= 13; id++)
        {
            shop.Topics.Add(new TopicEntity { Id = id, Name = new string('x', 3 * 1024 * 1024) });
        }

        (await shop.SaveChangesAsync()).ShouldBe(3);

        _database.Statements.Count.ShouldBe(5, "a transaction with a request for each document");
        (await _database.ExecuteAsync("SELECT RAW LENGTH(t.name) FROM topics AS t WHERE t.id > 10")).ShouldBe(["3145728", "3145728", "3145728"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should store new entities that refer to each other")]
    public async Task SaveChangesAsync_NewCircle_StoresIt()
    {
        await using ShopContext shop = CreateShop();
        CustomerEntity first = new() { Id = new CustomerId(7), Name = "Tim" };
        first.Referrer = new CustomerEntity { Id = new CustomerId(8), Name = "Vint", Referrer = first };
        shop.Customers.Add(first);

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await ReadAsync("customers", "7")).ShouldBe("""{"id":7,"name":"Tim","level":0,"referrerId":"8"}""");
        (await ReadAsync("customers", "8")).ShouldBe("""{"id":8,"name":"Vint","level":0,"referrerId":"7"}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should leave the references to a removed document as they are")]
    public async Task SaveChangesAsync_RemovedPrincipal_ChangesNoOtherDocument()
    {
        await using ShopContext shop = CreateShop();
        CustomerEntity ada = (await shop.Customers.Where(c => c.Id == new CustomerId(1)).Include(c => c.Orders).FirstOrDefaultAsync())!;
        OrderEntity order = ada.Orders![0];
        shop.Customers.Remove(ada);

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await _database.ExecuteAsync("SELECT RAW o.customerId FROM orders AS o WHERE o.id = 10")).ShouldBe(["\"1\""]);
        order.Note = "Alone";
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await _database.ExecuteAsync("SELECT RAW o.customerId FROM orders AS o WHERE o.id = 10")).ShouldBe(["\"1\""]);
        await using ShopContext other = CreateShop();
        (await other.Orders.Include(o => o.Customer).Where(o => o.Id == 10).FirstOrDefaultAsync())!.Customer.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should refuse a number that a document would change")]
    [InlineData(1e-30, "1E-30")]
    [InlineData(1.2345678901234568e-15, "1.2345678901234568E-15")]
    [InlineData(1e30, "1E+30")]
    [InlineData(double.NaN, "NaN")]
    public async Task SaveChangesAsync_NumberThatDoesNotFit_NamesTheProperty(double weight, string text)
    {
        await using ShopContext shop = CreateShop();
        ProductEntity pen = (await shop.Products.FindAsync(["PEN"]))!;
        pen.Weight = weight;
        _database.Statements.Clear();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            $"ProductEntity.Weight has a value that cannot be stored. {text} is a number that a document cannot have. Its numbers are decimal: they have at "
            + "most 28 decimal places, and none is larger than about 7.9E+28.");

        _database.Statements.ShouldBeEmpty();
        pen.Weight = 0.30000000000000004;
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await _database.ExecuteAsync("SELECT RAW p.weight FROM products AS p WHERE p.sku = 'PEN'")).ShouldBe(["0.30000000000000004"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should keep the answer of the database when no code tells what it is")]
    public async Task SaveChangesAsync_MissingCollection_KeepsTheAnswer()
    {
        await _database.ExecuteAsync("DROP COLLECTION topics");
        await using ShopContext shop = CreateShop();
        shop.Topics.Add(new TopicEntity { Id = 4, Name = "Cooking" });

        OrmException error = await Should.ThrowAsync<OrmException>(async () => await shop.SaveChangesAsync());

        error.Code.ShouldBe(OrmErrorCode.Unknown);
        error.Message.ShouldBe("TopicEntity cannot be saved. The inner exception has the answer of the database.");
        error.InnerException.ShouldBeOfType<DocumentClientException>().Diagnostics[0].Code.ShouldBe("CD01002");
    }

    private ShopContext CreateShop() => new(_database.Client);

    private async Task<string> ReadAsync(string collection, string id)
        => (await _database.ExecuteAsync($"SELECT RAW d FROM {collection} AS d WHERE META(d).id = '{id}'")).ShouldHaveSingleItem();

    private sealed class ReaderContext : DocumentOrmContext
    {
        public ReaderContext(DocumentClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<BlogEntity>();
            model.Collection<ReaderEntity>(reader => reader.HasOne(r => r.Blog).WithMany().HasField("info.blogId"));
        }
    }
}
