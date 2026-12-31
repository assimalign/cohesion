using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlQueryTests : ShopQueryTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public SqlQueryTests(ShopFixture shop)
        : base(shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should find the rows of a page first, and read what belongs to them only for these")]
    public async Task ToListAsync_PageWithRelatedValues_FindsTheRowsFirst()
    {
        await CheckAsync(shop => shop.Customers.OrderBy(c => c.Name).Take(2).Select(c => new { c.Name, Orders = c.Orders!.Count }),
            """
            WITH r0 AS (SELECT t0.* FROM "Customer" AS t0 ORDER BY t0."Name" LIMIT @p0),
             r1 AS (SELECT DISTINCT t0."Id" AS k0 FROM r0 AS t0)
             SELECT t0."Name", COALESCE(t1.c1, 0) FROM r0 AS t0
             LEFT JOIN (SELECT t0."CustomerId" AS c0, COUNT(*) AS c1 FROM r1 AS r
             JOIN "Order" AS t0 ON t0."CustomerId" = r.k0 GROUP BY t0."CustomerId") AS t1 ON t1.c0 = t0."Id" ORDER BY t0."Name"
            """);
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Total).Skip(1).Take(2).Select(o => new { o.Id, o.Customer!.Name }),
            """
            WITH r0 AS (SELECT t0.* FROM "Order" AS t0 ORDER BY t0."Total" LIMIT @p0 OFFSET @p1)
             SELECT t0."Id", t1."Name" FROM r0 AS t0 LEFT JOIN "Customer" AS t1 ON t1."Id" = t0."CustomerId" ORDER BY t0."Total"
            """);
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Customer!.Name).Take(2).Select(o => new { o.Id, o.Customer!.Name }),
            """SELECT t0."Id", t1."Name" FROM "Order" AS t0 LEFT JOIN "Customer" AS t1 ON t1."Id" = t0."CustomerId" ORDER BY t1."Name" LIMIT @p0""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should filter by the values of a row before those of its lists, in whatever order the query has them")]
    public async Task ToListAsync_ConditionOnAList_ComesLast()
    {
        const string statement = """
            WITH r0 AS (SELECT DISTINCT t0."Id" AS k0 FROM "Order" AS t0 WHERE t0."Total" > @p0)
             SELECT t0."Id" FROM "Order" AS t0
             LEFT JOIN (SELECT t0."OrderId" AS c0 FROM r0 AS r
             JOIN "OrderLine" AS t0 ON t0."OrderId" = r.k0 GROUP BY t0."OrderId") AS t1 ON t1.c0 = t0."Id"
             WHERE t0."Total" > @p0 AND t1.c0 IS NOT NULL
            """;

        await CheckAsync(shop => shop.Orders.Where(o => o.Total > 1 && o.Lines!.Any()).Select(o => o.Id), statement);
        await CheckAsync(shop => shop.Orders.Where(o => o.Lines!.Any() && o.Total > 1).Select(o => o.Id), statement);
        await CheckAsync(shop => shop.Orders.Where(o => o.Lines!.Any()).Where(o => o.Total > 1).Select(o => o.Id), statement);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should find the rows once for all lists, and the items once for all lists in them")]
    public async Task ToListAsync_ConditionWithSeveralLists_FindsTheRowsOnce()
    {
        await CheckAsync(shop => shop.Customers.Where(c => c.Name == "Ada").Select(c => new { Lines = c.Orders!.Sum(o => o.Lines!.Count), Most = c.Orders!.Max(o => o.Lines!.Sum(l => l.Quantity)) }),
            """
            WITH r0 AS (SELECT DISTINCT t0."Id" AS k0 FROM "Customer" AS t0 WHERE t0."Name" = @p0),
             r1 AS (SELECT DISTINCT t0."Id" AS k0 FROM r0 AS r JOIN "Order" AS t0 ON t0."CustomerId" = r.k0)
             SELECT COALESCE(t1.c1, 0), t2.c1 FROM "Customer" AS t0
             LEFT JOIN (SELECT t0."CustomerId" AS c0, CAST(SUM(COALESCE(t1.c1, 0)) AS BIGINT) AS c1 FROM r0 AS r
             JOIN "Order" AS t0 ON t0."CustomerId" = r.k0
             LEFT JOIN (SELECT t0."OrderId" AS c0, COUNT(*) AS c1 FROM r1 AS r
             JOIN "OrderLine" AS t0 ON t0."OrderId" = r.k0 GROUP BY t0."OrderId") AS t1 ON t1.c0 = t0."Id"
             GROUP BY t0."CustomerId") AS t1 ON t1.c0 = t0."Id"
             LEFT JOIN (SELECT t0."CustomerId" AS c0, MAX(COALESCE(t1.c1, 0)) AS c1 FROM r0 AS r
             JOIN "Order" AS t0 ON t0."CustomerId" = r.k0
             LEFT JOIN (SELECT t0."OrderId" AS c0, CAST(SUM(t0."Quantity") AS BIGINT) AS c1 FROM r1 AS r
             JOIN "OrderLine" AS t0 ON t0."OrderId" = r.k0 GROUP BY t0."OrderId") AS t1 ON t1.c0 = t0."Id"
             GROUP BY t0."CustomerId") AS t2 ON t2.c0 = t0."Id"
             WHERE t0."Name" = @p0
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should find the rows for a list without a join that only the results need")]
    public Task ToListAsync_ReferenceBeforeAList_IsJoinedOnce()
        => CheckAsync(shop => shop.Orders.Where(o => o.Total > 1).Select(o => new { o.Customer!.Name, o.Lines!.Count }),
            """
            WITH r0 AS (SELECT DISTINCT t0."Id" AS k0 FROM "Order" AS t0 WHERE t0."Total" > @p0)
             SELECT t1."Name", COALESCE(t2.c1, 0) FROM "Order" AS t0 LEFT JOIN "Customer" AS t1 ON t1."Id" = t0."CustomerId"
             LEFT JOIN (SELECT t0."OrderId" AS c0, COUNT(*) AS c1 FROM r0 AS r JOIN "OrderLine" AS t0 ON t0."OrderId" = r.k0
             GROUP BY t0."OrderId") AS t2 ON t2.c0 = t0."Id" WHERE t0."Total" > @p0
            """);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should read a list once for all functions of it")]
    public async Task ToListAsync_SeveralFunctionsOfAList_ShareTheGroups()
    {
        await CheckAsync(shop => shop.Customers.Select(c => new { Orders = c.Orders!.Count, Last = c.Orders!.Max(o => (int?)o.Id), High = c.Orders!.Count(o => o.Total > 10) }),
            """
            SELECT COALESCE(t1.c1, 0), t1.c2, COALESCE(t2.c1, 0) FROM "Customer" AS t0
             LEFT JOIN (SELECT t0."CustomerId" AS c0, COUNT(*) AS c1, MAX(t0."Id") AS c2 FROM "Order" AS t0 GROUP BY t0."CustomerId") AS t1 ON t1.c0 = t0."Id"
             LEFT JOIN (SELECT t0."CustomerId" AS c0, COUNT(*) AS c1 FROM "Order" AS t0 WHERE t0."Total" > @p0 GROUP BY t0."CustomerId") AS t2 ON t2.c0 = t0."Id"
            """);
        await CheckAsync(shop => shop.Customers.OrderByDescending(c => c.Orders!.Count).Take(2).Select(c => c.Orders!.Count),
            """
            SELECT COALESCE(t1.c1, 0) FROM "Customer" AS t0
             LEFT JOIN (SELECT t0."CustomerId" AS c0, COUNT(*) AS c1 FROM "Order" AS t0 GROUP BY t0."CustomerId") AS t1 ON t1.c0 = t0."Id"
             ORDER BY COALESCE(t1.c1, 0) DESC LIMIT @p0
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should return one number, and leave out what does not change it")]
    public async Task CountAsync_OrAnyAsync_ReturnsOneNumber()
    {
        await CheckAsync(shop => shop.Orders.Include(o => o.Customer).OrderBy(o => o.Customer!.Name).Where(o => o.Total > 5).Select(o => o.Lines!.Count).CountAsync(),
            """SELECT COUNT(*) FROM "Order" AS t0 WHERE t0."Total" > @p0""");
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Id).Skip(1).Take(2).CountAsync(),
            """SELECT COUNT(*) FROM (SELECT 1 FROM "Order" AS t0 LIMIT @p0 OFFSET @p1) AS t0""");
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Total).Take(2).Where(o => o.Id > 13).CountAsync(),
            """SELECT COUNT(*) FROM (SELECT t0."Total" AS c0, t0."Id" AS c1 FROM "Order" AS t0 ORDER BY t0."Total" LIMIT @p1) AS t0 WHERE t0.c1 > @p0""");
        await CheckAsync(shop => shop.Orders.Where(o => o.Total > 5).AnyAsync(),
            """SELECT COUNT(*) FROM (SELECT 1 FROM "Order" AS t0 WHERE t0."Total" > @p0 LIMIT @p1) AS t0""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Query: Should find the rows first when a second table has some of the values")]
    public async Task ToListAsync_EntityOverTwoTables_ReturnsTheValues()
    {
        await using SqlTestDatabase database = await SqlTestDatabase.CreateAsync(CrewContext.Script, CrewContext.Rows);
        await using CrewContext crews = new(database.Client);

        (await crews.Members.OrderByDescending(m => m.Motto).ThenBy(m => m.Id).Take(2).Select(m => new { m.Name, m.Motto, Mentored = m.Mentored!.Count }).ToListAsync())
            .ShouldBe([new { Name = "Ann", Motto = (string?)"Onward", Mentored = 2 }, new { Name = "Ben", Motto = (string?)null, Mentored = 0 }]);
        (await crews.Members.Where(m => m.Mentored!.Any() && m.Motto != "Onward").Select(m => m.Name).ToListAsync()).ShouldBeEmpty();
        (await crews.Crews.OrderBy(c => c.Id).Take(1).Select(c => c.Members!.Count(m => m.Motto == null)).ToListAsync()).ShouldBe([1]);
        (await crews.Crews.Where(c => c.Name != "Green" && c.Members!.Any(m => m.Motto == "Onward")).Select(c => c.Name).ToListAsync()).ShouldBe(["Red"]);
    }

    private Task CheckAsync<T>(Func<IOrmContext, IQueryable<T>> query, string statement) => CheckAsync(shop => query(shop).ToListAsync(), statement);

    private async Task CheckAsync<T>(Func<IOrmContext, ValueTask<T>> send, string statement)
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        await send(shop);

        _shop.Statements.ShouldBe([statement.ReplaceLineEndings("")]);
    }
}
