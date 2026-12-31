using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentQueryTests : ShopQueryTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public DocumentQueryTests(ShopFixture shop)
        : base(shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should find a known key by the id of the document, so that nothing else is read")]
    public async Task ToListAsync_KnownKey_ComparesTheId()
    {
        CustomerId[] ids = [new(1), new(3)];

        await CheckAsync(shop => shop.Customers.Where(c => c.Id == new CustomerId(1)),
            """SELECT RAW [META(t0).id, t0] FROM "customers" AS t0 WHERE META(t0).id = @p0""");
        await CheckAsync(shop => shop.Customers.Where(c => c.Name != "Ada" && ids.Contains(c.Id)),
            """SELECT RAW [META(t0).id, t0] FROM "customers" AS t0 WHERE t0."name" <> @p0 AND META(t0).id IN @p1""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should compare the field of a reference, so that an index on it can be used")]
    public async Task ToListAsync_Reference_ComparesItsField()
    {
        await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Id == new CustomerId(1)),
            """SELECT RAW [META(t0).id, t0] FROM "orders" AS t0 WHERE t0."customerId" = @p0""");
        await CheckAsync(shop => shop.Orders.Where(o => o.Customer!.Name == "Ada"),
            """SELECT RAW [META(t0).id, t0] FROM "orders" AS t0 LEFT JOIN "customers" AS t1 ON META(t1).id = t0."customerId" WHERE t1."name" = @p0""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should read the related documents of a count once for all results")]
    public Task ToListAsync_Count_GroupsTheRelatedDocuments()
        => CheckAsync(shop => shop.Customers.Where(c => c.Orders!.Count > 1),
            """
            SELECT RAW [META(t0).id, t0] FROM (SELECT x.k AS k, MAX(x.a0) AS a0 FROM ((SELECT META(t0).id AS k FROM "customers" AS t0) UNION ALL
             (SELECT t0."customerId" AS k, COUNT(*) AS a0 FROM "orders" AS t0 GROUP BY t0."customerId")) AS x GROUP BY x.k) AS g
             JOIN "customers" AS t0 ON META(t0).id = g.k WHERE COALESCE(g.a0, 0) > @p0
            """);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should count only what belongs to the known keys")]
    public Task ToListAsync_CountOfKnownKey_ReadsOnlyItsDocuments()
        => CheckAsync(shop => shop.Customers.Where(c => c.Id == new CustomerId(1) && c.Orders!.Count > 1),
            """
            SELECT RAW [META(t0).id, t0] FROM (SELECT x.k AS k, MAX(x.a0) AS a0 FROM ((SELECT k AS k FROM [@p0] AS k) UNION ALL
             (SELECT t0."customerId" AS k, COUNT(*) AS a0 FROM "orders" AS t0 WHERE t0."customerId" = @p0 GROUP BY t0."customerId")) AS x GROUP BY x.k) AS g
             JOIN "customers" AS t0 ON META(t0).id = g.k WHERE META(t0).id = @p0 AND COALESCE(g.a0, 0) > @p1
            """);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should find the documents of a page first, and read what belongs to them only for these")]
    public async Task ToListAsync_PageWithRelatedValues_FindsTheDocumentsFirst()
    {
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Total).Skip(1).Take(2).Select(o => new { o.Total, o.Customer!.Name }),
            """
            SELECT RAW [t0."total", t1."name"] FROM (SELECT RAW META(t0).id FROM "orders" AS t0 ORDER BY t0."total" LIMIT @p0 OFFSET @p1) AS k
             JOIN "orders" AS t0 ON META(t0).id = k LEFT JOIN "customers" AS t1 ON META(t1).id = t0."customerId" ORDER BY t0."total"
            """);
        await CheckAsync(shop => shop.Customers.OrderBy(c => c.Name).Take(2).Select(c => new { c.Name, Orders = c.Orders!.Count, Last = c.Orders!.Max(o => (int?)o.Id) }),
            """
            SELECT RAW [t0."name", COALESCE(g.a0, 0), g.a1] FROM (SELECT x.k AS k, MAX(x.a0) AS a0, MAX(x.a1) AS a1 FROM (
            (SELECT k AS k FROM (SELECT RAW META(t0).id FROM "customers" AS t0 ORDER BY t0."name" LIMIT @p0) AS k) UNION ALL
             (SELECT t0."customerId" AS k, COUNT(*) AS a0, MAX(t0."id") AS a1 FROM "orders" AS t0
             WHERE t0."customerId" IN (SELECT RAW META(t0).id FROM "customers" AS t0 ORDER BY t0."name" LIMIT @p0) GROUP BY t0."customerId")
            ) AS x GROUP BY x.k) AS g JOIN "customers" AS t0 ON META(t0).id = g.k ORDER BY t0."name"
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should filter by the values of a document before those of its lists, in whatever order the query has them")]
    public async Task ToListAsync_ConditionOnAList_ComesLast()
    {
        const string statement = """
            SELECT RAW [t0."total"] FROM "orders" AS t0 WHERE t0."total" > @p0 AND META(t0).id IN (SELECT DISTINCT RAW t0."orderId" FROM "orderLines" AS t0
             WHERE t0."orderId" IN (SELECT RAW META(t0).id FROM "orders" AS t0 WHERE t0."total" > @p0))
            """;

        await CheckAsync(shop => shop.Orders.Where(o => o.Total > 1 && o.Lines!.Any()).Select(o => o.Total), statement);
        await CheckAsync(shop => shop.Orders.Where(o => o.Lines!.Any() && o.Total > 1).Select(o => o.Total), statement);
        await CheckAsync(shop => shop.Orders.Where(o => o.Lines!.Any()).Where(o => o.Total > 1).Select(o => o.Total), statement);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should find the documents for a list without a join that only the results need")]
    public Task ToListAsync_ReferenceBeforeAList_IsJoinedOnce()
        => CheckAsync(shop => shop.Orders.Where(o => o.Total > 1).Select(o => new { o.Customer!.Name, o.Lines!.Count }),
            """
            SELECT RAW [t1."name", COALESCE(g.a0, 0)] FROM (SELECT x.k AS k, MAX(x.a0) AS a0 FROM (
            (SELECT META(t0).id AS k FROM "orders" AS t0 WHERE t0."total" > @p0) UNION ALL
             (SELECT t0."orderId" AS k, COUNT(*) AS a0 FROM "orderLines" AS t0
             WHERE t0."orderId" IN (SELECT RAW META(t0).id FROM "orders" AS t0 WHERE t0."total" > @p0) GROUP BY t0."orderId")
            ) AS x GROUP BY x.k) AS g JOIN "orders" AS t0 ON META(t0).id = g.k LEFT JOIN "customers" AS t1 ON META(t1).id = t0."customerId" WHERE t0."total" > @p0
            """);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should find the documents that have an item by the references of the items")]
    public async Task ToListAsync_AnyItem_LooksForTheReference()
    {
        await CheckAsync(shop => shop.Customers.Where(c => !c.Orders!.Any(o => o.Total > 1)).Select(c => c.Name),
            """
            SELECT RAW [t0."name"] FROM "customers" AS t0
             WHERE NOT IFMISSINGORNULL((META(t0).id IN (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0 WHERE t0."total" > @p0)), FALSE)
            """);
        await CheckAsync(shop => shop.Orders.Where(o => o.Total > 1 && o.Customer!.Orders!.Any(other => other.Total < 1)).Select(o => o.Total),
            """
            SELECT RAW [t0."total"] FROM "orders" AS t0 WHERE t0."total" > @p0 AND t0."customerId" IN (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0
             WHERE t0."customerId" IN (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0 WHERE t0."total" > @p0) AND t0."total" < @p1)
            """);
        await CheckAsync(shop => shop.Customers.OrderBy(c => c.Name).Take(2).Select(c => new { c.Name, HasOrders = c.Orders!.Any() }),
            """
            SELECT RAW [t0."name", IFMISSINGORNULL((META(t0).id IN (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0
             WHERE t0."customerId" IN (SELECT RAW META(t0).id FROM "customers" AS t0 ORDER BY t0."name" LIMIT @p0))), FALSE)]
             FROM (SELECT RAW META(t0).id FROM "customers" AS t0 ORDER BY t0."name" LIMIT @p0) AS k JOIN "customers" AS t0 ON META(t0).id = k ORDER BY t0."name"
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should read the lists in a list only for the known keys")]
    public Task ToListAsync_FunctionOfListsInAList_ReadsOnlyTheirDocuments()
        => CheckAsync(shop => shop.Customers.Where(c => c.Id == new CustomerId(1)).Select(c => c.Orders!.Sum(o => o.Lines!.Count)),
            """
            SELECT RAW [COALESCE(g.a0, 0)] FROM (SELECT x.k AS k, MAX(x.a0) AS a0 FROM ((SELECT k AS k FROM [@p0] AS k) UNION ALL
             (SELECT t0."customerId" AS k, SUM(COALESCE(g.a0, 0)) AS a0 FROM (SELECT x.k AS k, MAX(x.a0) AS a0 FROM (
            (SELECT META(t0).id AS k FROM "orders" AS t0 WHERE t0."customerId" = @p0) UNION ALL
             (SELECT t0."orderId" AS k, COUNT(*) AS a0 FROM "orderLines" AS t0
             WHERE t0."orderId" IN (SELECT RAW META(t0).id FROM "orders" AS t0 WHERE t0."customerId" = @p0) GROUP BY t0."orderId")
            ) AS x GROUP BY x.k) AS g JOIN "orders" AS t0 ON META(t0).id = g.k WHERE t0."customerId" = @p0 GROUP BY t0."customerId")
            ) AS x GROUP BY x.k) AS g JOIN "customers" AS t0 ON META(t0).id = g.k WHERE META(t0).id = @p0
            """);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should load relationships in one statement")]
    public async Task ToListAsync_Include_JoinsTheParts()
    {
        await CheckAsync(shop => shop.Customers.Where(c => c.Level == CustomerLevel.Gold).Include(c => c.Orders),
            """
            (SELECT RAW [0, META(t0).id, t0] FROM "customers" AS t0 WHERE t0."level" = @p0) UNION ALL
             (SELECT RAW [1, t0."customerId", META(t0).id, t0] FROM "orders" AS t0
             WHERE t0."customerId" IN (SELECT RAW META(t0).id FROM "customers" AS t0 WHERE t0."level" = @p0))
            """);
        await CheckAsync(shop => shop.Customers.Where(c => c.Id == new CustomerId(1)).Include(c => c.Orders),
            """
            (SELECT RAW [0, META(t0).id, t0] FROM "customers" AS t0 WHERE META(t0).id = @p0) UNION ALL
             (SELECT RAW [1, t0."customerId", META(t0).id, t0] FROM "orders" AS t0 WHERE t0."customerId" = @p0)
            """);
        await CheckAsync(shop => shop.Orders.Include(o => o.Customer),
            """
            (SELECT RAW [0, META(t0).id, t0] FROM "orders" AS t0) UNION ALL
             (SELECT RAW [1, t0, t1] FROM (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0) AS t0 JOIN "customers" AS t1 ON META(t1).id = t0)
            """);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should return one number, and leave out what does not change it")]
    public async Task CountAsync_OrAnyAsync_ReturnsOneNumber()
    {
        await CheckAsync(shop => shop.Orders.Include(o => o.Customer).OrderBy(o => o.Customer!.Name).Where(o => o.Total > 5).Select(o => o.Lines!.Count).CountAsync(),
            """SELECT RAW [COUNT(*)] FROM "orders" AS t0 WHERE t0."total" > @p0""");
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Id).Skip(1).Take(2).CountAsync(),
            """SELECT RAW [COUNT(*)] FROM (SELECT 1 FROM "orders" AS t0 LIMIT @p0 OFFSET @p1) AS t0""");
        await CheckAsync(shop => shop.Orders.OrderBy(o => o.Total).Take(2).Where(o => o.Id > 13).CountAsync(),
            """SELECT RAW [COUNT(*)] FROM (SELECT t0."total" AS c0, t0."id" AS c1 FROM "orders" AS t0 ORDER BY t0."total" LIMIT @p1) AS t0 WHERE t0.c1 > @p0""");
        await CheckAsync(shop => shop.Orders.Where(o => o.Total > 5).AnyAsync(),
            """SELECT RAW [COUNT(*)] FROM (SELECT 1 FROM "orders" AS t0 WHERE t0."total" > @p0 LIMIT @p1) AS t0""");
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
