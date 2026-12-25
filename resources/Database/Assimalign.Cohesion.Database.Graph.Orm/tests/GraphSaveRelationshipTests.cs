using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public sealed class GraphSaveRelationshipTests : SaveRelationshipTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should replace the edge of a relationship that leads to one entity")]
    public async Task SaveChangesAsync_ChangedReference_ReplacesTheEdge()
    {
        await using ShopContext shop = Data.CreateShop();
        OrderEntity order = (await shop.Orders.Include(o => o.Customer).Where(o => o.Id == 10).FirstOrDefaultAsync())!;
        order.Customer = await shop.Customers.FindAsync([new CustomerId(3)]);
        Data.Statements.Clear();

        (await shop.SaveChangesAsync()).ShouldBe(1);

        Data.Statements.ShouldBe(["""
            CALL () { FOR s IN @p0 MERGE (n:"Order" {"id": s[0]}) ON CREATE SET n."id" = 2/0 MATCH (n)<-[e:"ORDERS"]-(:"Customer") DELETE e } CALL () { FOR s IN @p1 MERGE (n:"Order" {"id": s[0]}) ON CREATE SET n."id" = 2/0 MERGE (t:"Customer" {"id": s[1]}) ON CREATE SET t."id" = 4/0 INSERT (n)<-[:"ORDERS"]-(t) }
            """]);
        (await Data.ReadOrdersAsync()).ShouldBe(["10 Linus", "11 Ada", "12 Grace", "13 "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should exchange one-to-one relationships with one statement")]
    public async Task SaveChangesAsync_OneToOneExchanged_StoresBoth()
    {
        await using CrewContext crews = Data.CreateCrews();
        List<BadgeEntity> badges = await crews.Badges.OrderBy(b => b.Code).Include(b => b.Member).ToListAsync();
        (badges[0].Member, badges[1].Member) = (badges[1].Member, badges[0].Member);
        Data.Statements.Clear();

        (await crews.SaveChangesAsync()).ShouldBe(2);

        Data.Statements.ShouldHaveSingleItem().ShouldEndWith("""
            INSERT (n)<-[:"BADGE"]-(t) WITH DISTINCT t MATCH (:"Badge")<-[:"BADGE"]-(t) WITH t, COUNT(*) AS c FILTER CASE WHEN c = 1 THEN TRUE ELSE 1/0 = 1 END }
            """);
        (await Data.ReadBadgesAsync()).ShouldBe(["A1 Ben", "B2 Ann", "X0 "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should give a node one edge when another save gave it one a moment before")]
    public async Task SaveChangesAsync_ReferenceChangedByAnother_ReplacesItsEdge()
    {
        await using ShopContext shop = Data.CreateShop();
        foreach (OrderEntity order in await shop.Orders.Include(o => o.Customer).Where(o => o.Id == 10 || o.Id == 13).ToListAsync())
        {
            order.Customer = await shop.Customers.FindAsync([new CustomerId(3)]);
        }

        await CompeteAsync("""
            MATCH (o:"Order"), (grace:Customer {id: 2}) WHERE o.id IN [10, 13] OPTIONAL MATCH (o)<-[e:ORDERS]-() DELETE e INSERT (grace)-[:ORDERS]->(o)
            """);

        (await shop.SaveChangesAsync()).ShouldBe(2);

        (await Data.Database.ReadAsync("""MATCH (o:"Order")<-[:ORDERS]-(c) WHERE o.id IN [10, 13] RETURN o.id, c.name ORDER BY o.id, c.name""")).ShouldBe(["10, Linus", "13, Linus"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should not repeat a many-to-many pair that another save added, or miss one that it removed")]
    public async Task SaveChangesAsync_PairsChangedByAnother_KeepsOneOfEach()
    {
        await using ShopContext shop = Data.CreateShop();
        ProductEntity book = (await shop.Products.Include(p => p.Topics).Where(p => p.Sku == "BOOK").FirstOrDefaultAsync())!;
        book.Topics!.RemoveAll(topic => topic.Id == 1);
        book.Topics.Add((await shop.Topics.FindAsync([3]))!);
        await CompeteAsync("MATCH (p:Product {sku: 'BOOK'})-[e:TOPICS]->(:Topic {id: 1}), (three:Topic {id: 3}) DELETE e INSERT (p)-[:TOPICS]->(three)");

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await Data.Database.ReadAsync("MATCH (:Product {sku: 'BOOK'})-[:TOPICS]->(t) RETURN t.id ORDER BY t.id")).ShouldBe(["2", "3"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should tell that another save took the one-to-one relationship")]
    public async Task SaveChangesAsync_OneToOneTakenByAnother_ReportsAlreadyExists()
    {
        await using CrewContext crews = Data.CreateCrews();
        BadgeEntity free = (await crews.Badges.FindAsync(["X0"]))!;
        free.Member = await crews.Members.FindAsync([3]);
        await CompeteAsync("MATCH (cleo:Member {id: 3}) INSERT (cleo)-[:BADGE]->(:Badge {code: 'C3'})");

        (await FailAsync(crews, OrmErrorCode.AlreadyExists)).Message.ShouldBe("BadgeEntity cannot be saved, because its key, or its place in a one-to-one relationship, is taken.");

        (await Data.ReadBadgesAsync()).ShouldBe(["A1 Ann", "B2 Ben", "C3 Cleo", "X0 "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Save: Should not relate a node by a property that looks like a foreign key")]
    public async Task SaveChangesAsync_PropertyBesideAReference_IsAnOrdinaryValue()
    {
        await using CrewContext crews = Data.CreateCrews();
        List<MemberEntity> members = await crews.Members.OrderBy(m => m.Id).Include(m => m.Crew).ToListAsync();
        members[0].CrewId = 2;
        members[2].Crew = members[0].Crew;

        (await crews.SaveChangesAsync()).ShouldBe(2);

        members.Select(member => $"{member.CrewId} {member.Crew!.Id}").ShouldBe(["2 1", "1 1", "2 1"]);
        (await Data.Database.ReadAsync("MATCH (c:Crew)-[:MEMBERS]->(m:Member) RETURN m.crewId, c.id ORDER BY m.id")).ShouldBe(["2, 1", "1, 1", "2, 1"]);
    }

    // Changes something in a transaction that ends a moment after the save arrived.
    private async Task CompeteAsync(string statement)
    {
        Func<Task> commit = await Data.CompeteAsync(statement);
        Data.Sending = text =>
        {
            Data.Sending = null;
            _ = Task.Delay(100).ContinueWith(_ => commit());
        };
    }
}
