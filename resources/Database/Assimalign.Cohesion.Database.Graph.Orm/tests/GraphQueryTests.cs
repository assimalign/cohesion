using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphQueryTests : ShopQueryTests, IClassFixture<ShopFixture>
{
    private const string customer = """n0."id", n0."name", n0."email", n0."homeStreet", n0."homeCity", n0."level" """;
    private const string order = """n0."id", n0."status", n0."total", n0."placedAt", n0."shippedAt", n0."note" """;

    private readonly ShopFixture _shop;
    private readonly CustomerId[] _ids = [new(1), new(3)];

    public GraphQueryTests(ShopFixture shop)
        : base(shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should search once for each known key, because one condition for all of them would read every node")]
    public async Task ToListAsync_KnownKeys_SearchesForEach()
    {
        await CheckAsync(shop => shop.Customers.Where(c => c.Id == new CustomerId(1)),
            $"""MATCH (n0:"Customer") WHERE n0."id" = @p0 RETURN {customer}""");
        await CheckAsync(shop => shop.Customers.Where(c => c.Name != "Ada" && _ids.Contains(c.Id)),
            $$"""
            CALL () { MATCH (n0:"Customer") WHERE n0."id" = @p1 RETURN n0 UNION ALL MATCH (n0:"Customer") WHERE n0."id" = @p2 RETURN n0 }
             FILTER n0."name" <> @p0 RETURN {{customer}}
            """);
        await CheckAsync(shop => shop.Customers.Where(c => _ids.Contains(c.Id) && c.Id == new CustomerId(1)),
            $"""MATCH (n0:"Customer") WHERE n0."id" = @p1 AND n0."id" IN @p0 RETURN {customer}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should put more keys than a statement can search for into one condition")]
    public async Task ToListAsync_ManyKeys_ComparesThemInOneCondition()
    {
        int[] keys = [.. Enumerable.Range(20, 5_001)];

        (await CheckAsync(shop => shop.Orders.Where(o => keys.Contains(o.Id)), $"""MATCH (n0:"Order") WHERE n0."id" IN @p0 RETURN {order}""")).ShouldBe(2);
        (await CheckAsync(shop => shop.Orders.Where(o => keys.Take(5_000).ToArray().Contains(o.Id)))).ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should let the database start at a related entity that a condition looks for")]
    public async Task ToListAsync_ValueOfAReference_IsPartOfTheFirstPattern()
    {
        await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Id == new CustomerId(1)),
            $"""MATCH (n0:"Order")<-[:"ORDERS"]-(n1:"Customer") WHERE n1."id" = @p0 RETURN {order}""");
        await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Referrer!.Name == "Ada" && o.Total > 5),
            $"""MATCH WALK (n0:"Order")<-[:"ORDERS"]-(n1:"Customer")-[:"REFERRER"]->(n2:"Customer") WHERE n2."name" = @p0 AND n0."total" > @p1 RETURN {order}""");
        await CheckAsync(shop => shop.Orders.Where(o => _ids.Contains(o.Customer!.Id)),
            $$"""
            CALL () { MATCH (n1:"Customer") WHERE n1."id" = @p0 RETURN n1 UNION ALL MATCH (n1:"Customer") WHERE n1."id" = @p1 RETURN n1 }
             MATCH (n0:"Order")<-[:"ORDERS"]-(n1:"Customer") RETURN {{order}}
            """);
        await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Name.ToUpper().StartsWith("A") && o.Total > 5),
            $"""MATCH (n0:"Order")<-[:"ORDERS"]-(n1:"Customer") WHERE toUpper(n1."name") STARTS WITH @p0 AND n0."total" > @p1 RETURN {order}""");
        await CheckAsync(shop => shop.Customers.Where(c => c.Referrer!.Name.StartsWith("A") && c.Profile!.Age == 54),
            $"""
            MATCH (n0:"Customer")-[:"PROFILE"]->(n2:"CustomerProfile") WHERE n2."age" = @p1
             OPTIONAL MATCH (n0)-[:"REFERRER"]->(n1:"Customer") FILTER n1."name" STARTS WITH @p0 RETURN {customer}
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should keep the entities without a related one when a condition can be true for them")]
    public async Task ToListAsync_ConditionThatIsTrueWithoutTheReference_IsNotPartOfTheFirstPattern()
    {
        const string orders = """MATCH (n0:"Order") OPTIONAL MATCH (n0)<-[:"ORDERS"]-(n1:"Customer") FILTER""";

        (await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Name != "Ada"),
            $"""{orders} (n1."name" = @p0) IS NOT TRUE RETURN {order}""")).ShouldBe(4);
        (await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Name == "Ada" || o.Total == 1),
            $"""{orders} (n1."name" = @p0 OR n0."total" = @p1) RETURN {order}""")).ShouldBe(3);
        (await CheckAsync(shop => shop.Orders.Where(o => (o.Customer!.Name ?? "none") == "none"),
            $"""{orders} COALESCE(n1."name", @p0) = @p1 RETURN {order}""")).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should read an edge class with its two ends")]
    public async Task ToListAsync_EdgeClass_ReadsItsEnds()
    {
        const string line = """e0."number", e0."quantity", e0."productSku", n1."id", n2."sku" """;

        await CheckAsync(shop => shop.Lines.Where(l => l.Order!.Id == 10 && l.Number == 2),
            $"""MATCH (n1:"Order")-[e0:"ORDER_LINE"]->(n2:"Product") WHERE n1."id" = @p0 AND e0."number" = @p1 RETURN {line}""");
        await CheckAsync(shop => shop.Lines.Where(l => l.Order!.Customer!.Id == new CustomerId(1) && l.Product!.Name == "Compilers"),
            $"""
            MATCH WALK (n3:"Customer")-[:"ORDERS"]->(n1:"Order")-[e0:"ORDER_LINE"]->(n2:"Product") WHERE n3."id" = @p0 AND n2."name" = @p1 RETURN {line}
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should calculate a value of a collection once for each result")]
    public async Task ToListAsync_Collection_IsANestedQuery()
    {
        await CheckAsync(shop => shop.Customers.Where(c => c.Orders!.Any(o => o.Total > 6)),
            $$"""
            MATCH (n0:"Customer") OPTIONAL CALL (n0) { MATCH (n0)-[:"ORDERS"]->(n1:"Order") WHERE n1."total" > @p0 RETURN TRUE AS a2 LIMIT 1 }
             FILTER a2 IS NOT NULL RETURN {{customer}}
            """);
        await CheckAsync(shop => shop.Customers.OrderBy(c => c.Orders!.Count).Select(c => c.Orders!.Count),
            """
            MATCH (n0:"Customer") CALL (n0) { MATCH (n0)-[:"ORDERS"]->(n1:"Order") RETURN COUNT(*) AS a2 }
             RETURN COALESCE(a2, 0) ORDER BY COALESCE(a2, 0) NULLS FIRST
            """);
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Id).Take(2).Select(o => o.Customer!.Orders!.Count),
            """
            MATCH (n0:"Order") WITH n0 ORDER BY n0."id" NULLS FIRST LIMIT @p0 OPTIONAL MATCH (n0)<-[:"ORDERS"]-(n1:"Customer")
             CALL (n1) { MATCH (n1)-[:"ORDERS"]->(n2:"Order") RETURN COUNT(*) AS a3 } RETURN COALESCE(a3, 0) ORDER BY n0."id" NULLS FIRST
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should load relationships in one statement")]
    public async Task ToListAsync_Include_AddsColumnsOrRows()
    {
        await CheckAsync(shop => shop.Orders.Include(o => o.Customer),
            """
            MATCH (n0:"Order") OPTIONAL MATCH (n0)<-[:"ORDERS"]-(n1:"Customer") RETURN n0."id", n0."status", n0."total", n0."placedAt", n0."shippedAt",
             n0."note", n1."id", n1."name", n1."email", n1."homeStreet", n1."homeCity", n1."level"
            """);
        await CheckAsync(shop => shop.Topics.Where(t => t.Id == 1).Include(t => t.Products),
            """
            MATCH (n0:"Topic") WHERE n0."id" = @p0 CALL (n0) { RETURN 0 AS p, [n0."id", n0."name"] AS r UNION ALL
             MATCH (n0)<-[:"TOPICS"]-(n1:"Product") RETURN 1 AS p, [n1."sku", n1."name", n1."weight", n0."id"] AS r } RETURN p, r
            """);
        // Two topics can have the same product, whose topics are read once.
        await CheckAsync(shop => shop.Topics.OrderBy(t => t.Name).Take(2).Include(t => t.Products).ThenInclude(p => p.Topics),
            """
            MATCH (n0:"Topic") WITH n0 ORDER BY n0."name" NULLS FIRST, n0."id" NULLS FIRST LIMIT @p0 CALL (n0) { RETURN 0 AS p, [n0."id", n0."name"] AS r UNION ALL
             MATCH (n0)<-[:"TOPICS"]-(n1:"Product") RETURN 1 AS p, [n1."sku", n1."name", n1."weight", n0."id"] AS r } RETURN p, r UNION ALL
             MATCH (n0:"Topic") WITH n0 ORDER BY n0."name" NULLS FIRST, n0."id" NULLS FIRST LIMIT @p0
             CALL (n0) { MATCH (n0)<-[:"TOPICS"]-(n1:"Product") RETURN n1 } WITH DISTINCT n1
             CALL (n1) { MATCH (n1)-[:"TOPICS"]->(n2:"Topic") RETURN 2 AS p, [n2."id", n2."name", n1."sku"] AS r } RETURN p, r
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Query: Should return one number, and leave out what does not change it")]
    public async Task CountAsync_OrAnyAsync_ReturnsOneNumber()
    {
        (await CheckAsync(shop => shop.Orders.Include(o => o.Customer).OrderBy(o => o.Customer!.Name).Where(o => o.Total > 5).Select(o => o.Lines!.Count).CountAsync(),
            """MATCH (n0:"Order") WHERE n0."total" > @p0 RETURN COUNT(*)""")).ShouldBe(3);
        (await CheckAsync(shop => shop.Orders.OrderBy(o => o.Id).Skip(1).Take(2).CountAsync(),
            """MATCH (n0:"Order") WITH n0 SKIP @p0 LIMIT @p1 RETURN COUNT(*)""")).ShouldBe(2);
        (await CheckAsync(shop => shop.Orders.OrderBy(o => o.Total).Take(2).Where(o => o.Id > 13).CountAsync(),
            """MATCH (n0:"Order") WITH n0 ORDER BY n0."total" NULLS FIRST LIMIT @p0 FILTER n0."id" > @p1 RETURN COUNT(*)""")).ShouldBe(1);
        (await CheckAsync(shop => shop.Orders.Where(o => o.Total > 5).AnyAsync(),
            """MATCH (n0:"Order") WHERE n0."total" > @p0 WITH n0 LIMIT @p1 RETURN COUNT(*)""")).ShouldBeTrue();
    }

    private async Task<int> CheckAsync<T>(Func<IOrmContext, IQueryable<T>> query, string? statement = null)
        => (await CheckAsync(shop => query(shop).ToListAsync(), statement)).Count;

    private async Task<T> CheckAsync<T>(Func<IOrmContext, ValueTask<T>> send, string? statement = null)
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        T result = await send(shop);

        _shop.Statements.Count.ShouldBe(1);
        if (statement is not null)
        {
            _shop.Statements[0].ShouldBe(statement.ReplaceLineEndings("").Replace("  ", " ").TrimEnd());
        }

        return result;
    }
}
