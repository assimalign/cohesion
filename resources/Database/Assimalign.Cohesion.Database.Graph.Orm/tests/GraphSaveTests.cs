using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphSaveTests : IAsyncLifetime
{
    private GraphTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await GraphTestDatabase.CreateAsync(ShopContext.Statements);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should create a node that has only the properties with a value")]
    public async Task SaveChangesAsync_AddedEntity_LeavesOutWhatHasNoValue()
    {
        await using ShopContext shop = CreateShop();
        shop.Customers.Add(new CustomerEntity { Id = new CustomerId(7), Name = "Edsger", Home = new Address("7 Path", null), Level = CustomerLevel.Silver });

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""
            CALL () { FOR s IN @p0 MERGE (n:"Customer" {"id": s[0]}) ON CREATE SET n."name" = s[1], n."email" = s[2], n."homeStreet" = s[3], n."homeCity" = s[4], n."level" = s[5] ON MATCH SET n."id" = 1/0 }
            """]);
        (await _database.ReadAsync("MATCH (c:Customer {id: 7}) RETURN c.name, c.email, c.homeStreet, c.homeCity, c.level")).ShouldBe(["Edsger, null, 7 Path, null, 1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should only write the properties that changed, and keep the ones that the model does not have")]
    public async Task SaveChangesAsync_ChangedEntity_WritesTheChangedProperties()
    {
        await _database.ExecuteAsync("MATCH (c:Customer {id: 1}) SET c.vip = TRUE");
        await using ShopContext shop = CreateShop();
        CustomerEntity ada = (await shop.Customers.FindAsync([new CustomerId(1)]))!;
        ada.Name = "Augusta";
        ada.Email = null;
        ada.Home = new Address("1 Main St", "Paris");
        await _database.ExecuteAsync("MATCH (c:Customer {id: 1}) SET c.level = 0");

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""
            CALL () { FOR s IN @p0 MERGE (n:"Customer" {"id": s[0]}) ON CREATE SET n."id" = 2/0 ON MATCH SET n."name" = s[1], n."email" = s[2], n."homeCity" = s[3] }
            """]);
        (await _database.ReadAsync("MATCH (c:Customer {id: 1}) RETURN c.name, c.email, c.homeStreet, c.homeCity, c.level, c.vip")).ShouldBe(["Augusta, null, 1 Main St, Paris, 0, True"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should delete the node of a removed entity with the edges for its relationships, and forget the entity")]
    public async Task SaveChangesAsync_RemovedEntity_DeletesIt()
    {
        await using ShopContext shop = CreateShop();
        shop.Topics.Remove((await shop.Topics.FindAsync([2]))!);
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""
            CALL () { FOR s IN @p0 MERGE (n:"Topic" {"id": s[0]}) ON CREATE SET n."id" = 2/0 MATCH (n)<-[e:"TOPICS"]-(:"Product") DELETE e } CALL () { FOR s IN @p1 MERGE (n:"Topic" {"id": s[0]}) ON CREATE SET n."id" = 2/0 FILTER CASE WHEN NOT EXISTS { (n)-[]-() } THEN TRUE ELSE 3/0 = 1 END DELETE n }
            """]);
        (await _database.ReadAsync("MATCH (p:Product) OPTIONAL MATCH (p)-[:TOPICS]->(t) RETURN p.sku, t.id ORDER BY p.sku")).ShouldBe(["BOOK, 1", "MUG, null", "PEN, null"]);
        (await shop.Topics.FindAsync([2])).ShouldBeNull();
        _database.Statements.Count.ShouldBe(1, "the context asks the database again");
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should not remove a node to which others have edges")]
    [InlineData("a relationship of the model", "")]
    [InlineData("an edge that the model does not have", "MATCH (o:\"Order\" {id: 13}) INSERT (:Auditor)-[:CHECKED]->(o)")]
    public async Task SaveChangesAsync_RemovedEntityWithEdges_ReportsStillReferenced(string reason, string statement)
    {
        await using ShopContext shop = CreateShop();
        if (statement.Length > 0)
        {
            await _database.ExecuteAsync(statement);
            shop.Orders.Remove((await shop.Orders.FindAsync([13]))!);
        }
        else
        {
            shop.Customers.Remove((await shop.Customers.FindAsync([new CustomerId(1)]))!);
        }

        OrmException error = await Should.ThrowAsync<OrmException>(async () => await shop.SaveChangesAsync());

        error.Code.ShouldBe(OrmErrorCode.StillReferenced, reason);
        error.Message.ShouldBe($"{(statement.Length > 0 ? "OrderEntity" : "CustomerEntity")} cannot be removed, because other nodes still have edges to it. "
            + "Remove them as well, or load the relationships and take it out of them.");
        (await _database.ReadAsync("MATCH (n) WHERE n.id = 13 OR n.name = 'Ada' RETURN COUNT(*)")).ShouldBe(["2"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should send everything as one statement that first removes and then adds")]
    public async Task SaveChangesAsync_ManyKindsOfChanges_SendsOneStatement()
    {
        await using ShopContext shop = CreateShop();
        CustomerEntity ada = (await shop.Customers.Include(c => c.Orders, o => o.Include(o => o.Lines, l => l.Include(l => l.Product))).Where(c => c.Id == new CustomerId(1)).FirstOrDefaultAsync())!;
        shop.Orders.Remove((await shop.Orders.FindAsync([13]))!);
        ada.Orders![0].Lines![0] = ada.Orders[0].Lines![0] with { Number = 7 };
        ada.Orders[1].Customer = new CustomerEntity { Id = new CustomerId(7), Name = "Edsger" };
        ada.Name = "Augusta";
        _database.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(6);

        string text = _database.Statements.ShouldHaveSingleItem();
        string[] parts = [.. text.Split("CALL () { FOR s IN ").Skip(1).Select(part => part.Contains("DELETE e", StringComparison.Ordinal) ? "remove edges"
            : part.Contains("DELETE n", StringComparison.Ordinal) ? "remove nodes" : part.Contains("INSERT", StringComparison.Ordinal) ? "add edges" : "write nodes")];
        parts.ShouldBe(["remove edges", "remove edges", "remove nodes", "write nodes", "write nodes", "add edges", "add edges"]);
        (await _database.ReadAsync("""MATCH (c:Customer)-[:ORDERS]->(o:"Order")-[l:ORDER_LINE]->(p) RETURN c.name, o.id, l.number, p.sku ORDER BY o.id, l.number"""))
            .ShouldBe(["Augusta, 10, 2, PEN", "Augusta, 10, 7, BOOK", "Edsger, 11, 1, MUG", "Grace, 12, 1, BOOK"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should store new entities that refer to each other")]
    public async Task SaveChangesAsync_NewCircle_StoresIt()
    {
        await using ShopContext shop = CreateShop();
        CustomerEntity first = new() { Id = new CustomerId(7), Name = "Tim" };
        first.Referrer = new CustomerEntity { Id = new CustomerId(8), Name = "Vint", Referrer = first };
        shop.Customers.Add(first);

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ReadAsync("MATCH (c:Customer)-[:REFERRER]->(r:Customer) WHERE c.id > 6 RETURN c.name, r.name ORDER BY c.id")).ShouldBe(["Tim, Vint", "Vint, Tim"]);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should refuse a value that the database cannot have")]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    public async Task SaveChangesAsync_NumberThatDoesNotFit_NamesTheProperty(double weight)
    {
        await using ShopContext shop = CreateShop();
        ProductEntity pen = (await shop.Products.FindAsync(["PEN"]))!;
        pen.Weight = weight;
        _database.Statements.Clear();

        (await Should.ThrowAsync<InvalidOperationException>(async () => await shop.SaveChangesAsync())).Message.ShouldBe(
            $"ProductEntity.Weight has a value that cannot be stored. {weight.ToString(CultureInfo.InvariantCulture)} is a number that a Graph database cannot have. "
            + "Every other number of its type is possible.");

        _database.Statements.ShouldBeEmpty();
        pen.Weight = double.Epsilon;
        (await shop.SaveChangesAsync()).ShouldBe(1);
        (await _database.ExecuteAsync("MATCH (p:Product {sku: 'PEN'}) RETURN p.weight"))[0].ShouldBe([double.Epsilon]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should follow the types that the database declares, and keep its answer when a value does not fit")]
    public async Task SaveChangesAsync_DeclaredTypes_FollowsThem()
    {
        await _database.ExecuteAsync("""
            ALTER CURRENT GRAPH TYPE SET { (:Product => {sku :: STRING NOT NULL, name :: STRING NOT NULL, weight :: FLOAT32}), (:Topic => {id :: INT8 NOT NULL, name :: STRING}),
                (:Product)-[:TOPICS => {}]->(:Topic) }
            """);
        await using ShopContext shop = CreateShop();
        ProductEntity pen = (await shop.Products.FindAsync(["PEN"]))!;
        pen.Weight = 0.5;
        pen.Topics = [new TopicEntity { Id = 100, Name = "Ink" }];

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await _database.ReadAsync("MATCH (p:Product)-[:TOPICS]->(t:Topic {id: 100}) RETURN p.sku, p.weight, t.name")).ShouldBe(["PEN, 0.5, Ink"]);
        shop.Topics.Add(new TopicEntity { Id = 1_000, Name = "Too large" });
        OrmException error = await Should.ThrowAsync<OrmException>(async () => await shop.SaveChangesAsync());
        error.Code.ShouldBe(OrmErrorCode.Unknown);
        error.Message.ShouldBe("The database refused the changes, so nothing was saved. The inner exception has its answer.");
        error.InnerException.ShouldBeOfType<GraphClientException>().Diagnostics.ShouldNotBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should find the nodes without an index too")]
    public async Task SaveChangesAsync_NoIndex_StoresTheChanges()
    {
        await using PersonContext context = new(_database.Client);
        context.People.Add(new PersonEntity { Id = 1, Name = "Ada", PasswordHash = "" });
        context.People.Add(new PersonEntity { Id = 2, Name = "Grace", PasswordHash = "" });
        await context.SaveChangesAsync();
        (await context.People.FindAsync([2]))!.City = "Arlington";

        (await context.SaveChangesAsync()).ShouldBe(1);

        (await _database.ReadAsync("MATCH (p:Person) RETURN p.id, p.name, p.city ORDER BY p.id")).ShouldBe(["1, Ada, null", "2, Grace, Arlington"]);
    }

    private ShopContext CreateShop() => new(_database.Client);
}
