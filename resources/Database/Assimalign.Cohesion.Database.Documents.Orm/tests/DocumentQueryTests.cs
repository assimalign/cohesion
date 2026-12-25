using System;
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

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Query: Should start from a known key, because a condition would read every document")]
    public async Task ToListAsync_KnownKey_StartsFromIt()
    {
        CustomerId[] ids = [new(1), new(3)];

        await CheckAsync(shop => shop.Customers.Where(c => c.Id == new CustomerId(1)),
            """SELECT RAW [META(t0).id, t0] FROM [@p0] AS k JOIN "customers" AS t0 ON META(t0).id = k""");
        await CheckAsync(shop => shop.Customers.Where(c => c.Name != "Ada" && ids.Contains(c.Id)),
            """SELECT RAW [META(t0).id, t0] FROM @p1 AS k JOIN "customers" AS t0 ON META(t0).id = k WHERE t0."name" <> @p0""");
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
            (SELECT RAW [0, META(t0).id, t0] FROM [@p0] AS k JOIN "customers" AS t0 ON META(t0).id = k) UNION ALL
             (SELECT RAW [1, t0."customerId", META(t0).id, t0] FROM "orders" AS t0 WHERE t0."customerId" = @p0)
            """);
        await CheckAsync(shop => shop.Orders.Include(o => o.Customer),
            """
            (SELECT RAW [0, META(t0).id, t0] FROM "orders" AS t0) UNION ALL
             (SELECT RAW [1, t0, t1] FROM (SELECT DISTINCT RAW t0."customerId" FROM "orders" AS t0) AS t0 JOIN "customers" AS t1 ON META(t1).id = t0)
            """);
    }

    private async Task CheckAsync<T>(Func<IOrmContext, IOrmQuery<T>> query, string statement)
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        await query(shop).ToListAsync();

        _shop.Statements.ShouldBe([statement.ReplaceLineEndings("")]);
    }
}
