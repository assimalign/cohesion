using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Checks what a query returns. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopQueryTests
{
    private readonly ShopData _shop;

    protected ShopQueryTests(ShopData shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should order by values, relationships and counts")]
    public async Task OrderBy_ValueRelationshipOrCount_ReturnsTheOrder()
    {
        await using IOrmContext shop = _shop.CreateShop();

        (await FindAsync(shop.Orders.OrderByDescending(o => o.Status).ThenBy(o => o.Total))).ShouldBe("Order 21, Order 12, Order 20, Order 10, Order 13, Order 11");
        (await FindAsync(shop.Orders.OrderBy(o => o.Customer!.Name).ThenByDescending(o => o.Id))).ShouldBe("Order 13, Order 21, Order 20, Order 11, Order 10, Order 12");
        (await FindAsync(shop.Customers.OrderByDescending(c => c.Orders!.Count).ThenBy(c => c.Name))).ShouldBe(" alan , Ada, Grace, ALAN, Linus");
        (await FindAsync(shop.Customers.OrderBy(c => c.Orders!.Any()).ThenBy(c => c.Id))).ShouldBe("Linus, ALAN, Ada, Grace,  alan ");
        (await FindAsync(shop.Customers.OrderBy(c => c.Home!.City == "London").ThenBy(c => c.Id))).ShouldBe("Grace, Linus,  alan , ALAN, Ada");
        (await FindAsync(shop.Customers.OrderByDescending(c => c.Id))).ShouldBe("ALAN,  alan , Linus, Grace, Ada");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should put all results without a value to order by in one place")]
    public async Task OrderBy_ValueMissingForSeveralReasons_ContinuesWithTheNextOrder()
    {
        await using IOrmContext shop = _shop.CreateShop();

        // There is no value because of the choice or of the order, and because of the orders or of the customer who has none.
        (await FindAsync(shop.Orders.OrderBy(o => o.Note != null ? null : o.ShippedAt).ThenByDescending(o => o.Id)))
            .ShouldBe("Order 21, Order 20, Order 13, Order 11, Order 10, Order 12");
        (await FindAsync(shop.Customers.OrderBy(c => c.Orders!.Min(o => o.ShippedAt)).ThenBy(c => c.Id))).ShouldBe("Ada, Linus, ALAN,  alan , Grace");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should replace the order with a second OrderBy")]
    public async Task OrderBy_Twice_KeepsTheLast()
    {
        await using IOrmContext shop = _shop.CreateShop();

        (await FindAsync(shop.Orders.OrderByDescending(o => o.Status).ThenBy(o => o.Note).OrderBy(o => o.Id))).ShouldBe("Order 10, Order 11, Order 12, Order 13, Order 20, Order 21");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should refuse an order that means nothing in a database")]
    public async Task OrderBy_EntityOrNoFirstOrder_Refuses()
    {
        await using IOrmContext shop = _shop.CreateShop();

        await Should.ThrowAsync<NotSupportedException>(async () => await shop.Orders.OrderBy(o => o.Customer).ToListAsync());
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should return a page")]
    public async Task SkipAndTake_InBothOrders_ReturnThePage()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> orders = shop.Orders.OrderBy(o => o.Id);

        (await FindAsync(orders.Skip(1).Take(2))).ShouldBe("Order 11, Order 12");
        (await FindAsync(orders.Take(3).Skip(1))).ShouldBe("Order 11, Order 12");
        (await FindAsync(orders.Take(5).Take(2))).ShouldBe("Order 10, Order 11");
        (await FindAsync(orders.Take(2).Take(5))).ShouldBe("Order 10, Order 11");
        (await FindAsync(orders.Skip(2).Skip(2))).ShouldBe("Order 20, Order 21");
        (await FindAsync(orders.Take(0))).ShouldBeEmpty();
        Should.Throw<ArgumentOutOfRangeException>(() => orders.Take(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => orders.Skip(-1));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should apply what follows a page to the page only")]
    public async Task Take_FollowedByMore_ContinuesWithThePage()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> page = shop.Orders.OrderBy(o => o.Id).Take(3);

        (await FindAsync(page.Where(o => o.Total > 10))).ShouldBe("Order 10, Order 12");
        (await FindAsync(page.OrderByDescending(o => o.Total))).ShouldBe("Order 12, Order 10, Order 11");
        (await FindAsync(page.Where(o => o.Customer!.Name == "Ada").Select(o => o.Customer!.Name + o.Id))).ShouldBe("Ada10, Ada11");
        (await FindAsync(page.Where(o => o.Total > 1).Take(2).Where(o => o.Lines!.Any(l => l.Quantity == 1)))).ShouldBe("Order 10, Order 11");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should read what belongs to its results when several have the same place in the order")]
    public async Task Take_SeveralWithTheSamePlace_ReadsWhatBelongsToTheResults()
    {
        Dictionary<int, string> known = _shop.Orders.ToDictionary(o => o.Id, Describe);
        for (int count = 1; count < 6; count++)
        {
            await using IOrmContext shop = _shop.CreateShop();
            IQueryable<OrderEntity> query = shop.Orders.OrderBy(o => o.Status).Take(count);

            var values = await query.Select(o => new { o.Id, o.Customer!.Name, Lines = o.Lines!.Count, Last = o.Lines!.Max(l => (int?)l.Number) }).ToListAsync();
            List<OrderEntity> loaded = await query.Include(o => o.Customer).Include(o => o.Lines).ToListAsync();

            values.Count.ShouldBe(count);
            values.Select(x => $"{x.Name}: {x.Lines} {x.Last}").ShouldBe(values.Select(x => known[x.Id]));
            loaded.Count.ShouldBe(count);
            loaded.Select(Describe).ShouldBe(loaded.Select(o => known[o.Id]));
        }

        static string Describe(OrderEntity order) => $"{order.Customer?.Name}: {order.Lines!.Count} {order.Lines.Max(l => (int?)l.Number)}";
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should return the first result or the default")]
    public async Task FirstOrDefaultAsync_ResultOrNone_ReturnsFirstOrDefault()
    {
        await using IOrmContext shop = _shop.CreateShop();

        OrderEntity? highest = await shop.Orders.OrderByDescending(o => o.Total).FirstOrDefaultAsync();
        OrderEntity? none = await shop.Orders.Where(o => o.Id < 0).FirstOrDefaultAsync();
        int noId = await shop.Orders.Where(o => o.Id < 0).Select(o => o.Id).FirstOrDefaultAsync();

        highest!.Id.ShouldBe(12);
        none.ShouldBeNull();
        noId.ShouldBe(0);
        _shop.Statements[^1].ShouldEndWith(" LIMIT @p1");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should count its results")]
    public async Task CountAsync_ConditionsAndPages_ReturnsTheNumberOfResults()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> orders = shop.Orders.OrderByDescending(o => o.Total);

        (await shop.Orders.CountAsync()).ShouldBe(6);
        (await orders.Where(o => o.Total > 5).CountAsync()).ShouldBe(3);
        (await orders.Where(o => o.Id < 0).CountAsync()).ShouldBe(0);
        (await orders.Skip(1).Take(3).CountAsync()).ShouldBe(3);
        (await orders.Skip(4).Take(3).CountAsync()).ShouldBe(2);
        (await orders.Skip(7).CountAsync()).ShouldBe(0);
        (await orders.Take(0).CountAsync()).ShouldBe(0);
        (await orders.Select(o => new { o.Customer!.Name, o.Total }).Where(x => x.Name == "Ada").CountAsync()).ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should count what a condition finds in the page before it")]
    public async Task CountAsync_ConditionAfterAPage_CountsInThePage()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> highest = shop.Orders.OrderByDescending(o => o.Total).Take(3);
        IQueryable<OrderEntity> lowest = shop.Orders.OrderBy(o => o.Total).ThenBy(o => o.Id).Take(3);

        (await highest.Where(o => o.Total > 5).CountAsync()).ShouldBe(3);
        (await lowest.Where(o => o.Total > 5).CountAsync()).ShouldBe(0);
        (await highest.Where(o => o.Customer!.Name == "Ada").CountAsync()).ShouldBe(1);
        (await highest.OrderBy(o => o.Id).Where(o => o.Total > 5).Skip(1).Take(5).CountAsync()).ShouldBe(2);
        (await highest.Where(o => o.Total > 5).Take(2).Where(o => o.Customer!.Name == "Ada").CountAsync()).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should find out whether it has a result")]
    public async Task AnyAsync_ResultOrNone_ReturnsWhetherThereIsOne()
    {
        await using IOrmContext shop = _shop.CreateShop();

        (await shop.Orders.AnyAsync()).ShouldBeTrue();
        (await shop.Orders.Where(o => o.Id < 0).AnyAsync()).ShouldBeFalse();
        (await shop.Orders.OrderBy(o => o.Id).Skip(5).AnyAsync()).ShouldBeTrue();
        (await shop.Orders.OrderBy(o => o.Id).Skip(6).AnyAsync()).ShouldBeFalse();
        (await shop.Orders.Take(0).AnyAsync()).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should let a loop over the results use the context")]
    public async Task AsAsyncEnumerable_WithQueriesInTheLoop_ReturnsAll()
    {
        await using IOrmContext shop = _shop.CreateShop();
        List<string?> names = [];

        await foreach (OrderEntity order in shop.Orders.Where(o => o.Total > 7).OrderBy(o => o.Id).AsAsyncEnumerable())
        {
            names.Add(await shop.Orders.Where(o => o.Id == order.Id).Select(o => o.Customer!.Name).FirstOrDefaultAsync());
        }

        names.ShouldBe(["Ada", "Grace", " alan "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should accept the query syntax of C#")]
    public async Task QuerySyntax_WhereOrderBySelect_ReturnsTheResults()
    {
        await using IOrmContext shop = _shop.CreateShop();

        var orders = await (from order in shop.Orders
                            where order.Total > 1
                            orderby order.Total descending, order.Id
                            select new { order.Id, order.Customer!.Name }).ToListAsync();

        orders.Select(x => $"{x.Id} {x.Name}").ShouldBe(["12 Grace", "10 Ada", "21  alan ", "11 Ada"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should start two queries from one")]
    public async Task Where_OnSharedQuery_LeavesItAsItIs()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<CustomerEntity> gold = shop.Customers.Where(c => c.Level == CustomerLevel.Gold);

        (await FindAsync(gold.Where(c => c.Orders!.Count(o => o.Total > 10) > 0))).ShouldBe("Ada");
        (await FindAsync(gold.OrderBy(c => c.Id))).ShouldBe("Ada,  alan ");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should read variables when it is sent, and pass values as parameters")]
    public async Task ToListAsync_Variables_AreParameters()
    {
        await using IOrmContext shop = _shop.CreateShop();
        string name = "Ada";
        IQueryable<CustomerEntity> query = shop.Customers.Where(c => c.Name == name);

        name = "x' OR 1 = 1 --";

        (await FindAsync(query)).ShouldBeEmpty();
        _shop.Statements[^1].ShouldContain("ame\" = @p0");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should find the entities through the class that they derive from")]
    public async Task Query_BaseClass_ReturnsTheEntities()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<Customer> customers = shop.Customers;

        List<Customer> found = await customers.Where(c => c.Level != CustomerLevel.Silver).OrderBy(c => c.Name).Take(2).ToListAsync();
        Customer? first = await customers.Where(c => c.Name == "Ada").FirstOrDefaultAsync();

        found.ShouldAllBe(customer => customer is CustomerEntity);
        found.Select(c => c.Name).ShouldBe(_shop.Customers.Where(c => c.Level != CustomerLevel.Silver).OrderBy(c => c.Name, StringComparer.Ordinal).Take(2).Select(c => c.Name));
        first.ShouldBeSameAs(await shop.Customers.FindAsync([new CustomerId(1)]));
        (await customers.Select(c => c.Name).CountAsync()).ShouldBe(5);
        Should.Throw<NotSupportedException>(() => customers.OfType<CustomerEntity>());
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should refuse a call without a translation in the line that makes it")]
    public async Task Query_CallWithoutTranslation_RefusesIt()
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        Refuse(() => shop.Orders.Distinct(), "OrderEntity.Distinct()");
        Refuse(() => shop.Orders.Include(o => o.Customer).Where(o => o.Id > 1).Reverse(), "OrderEntity.Include(Customer).Where(o => (o.Id > 1)).Reverse()");
        Refuse(() => shop.Orders.Select(o => o.Total).Distinct(), "OrderEntity.Select(o => o.Total).Distinct()");
        Refuse(() => shop.Orders.GroupBy(o => o.Status), "OrderEntity.GroupBy(o => o.Status)");
        Refuse(() => shop.Orders.Where((o, i) => i > 0), "OrderEntity.Where((o, i) => (i > 0))");
        Refuse(() => shop.Orders.Take(1..2), "OrderEntity.Take(1..2)");
        Refuse(() => shop.Orders.Concat(shop.Orders), "OrderEntity.Concat(OrderEntity)");
        Refuse(() => shop.Orders.OfType<object>(), "OrderEntity.OfType()");
        Refuse(() => shop.Orders.SelectMany(o => o.Lines!), "OrderEntity.SelectMany(o => o.Lines)");
        _shop.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should refuse a call that waits for the results")]
    public async Task Query_BlockingCall_NamesTheAsynchronousOnes()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<OrderEntity> query = shop.Orders.Where(o => o.Id > 1);

        Action[] calls =
        [
            () => shop.Orders.ToList(), () => query.ToList(), () => query.Select(o => o.Id).ToArray(), () => query.Count(), () => query.First(), () => query.Any(o => o.Id > 2),
            () => query.Max(o => o.Total),
            () =>
            {
                foreach (OrderEntity _ in shop.Orders)
                {
                }
            }
        ];

        calls.ShouldAllBe(call => Should.Throw<NotSupportedException>(call).Message.StartsWith("This would block the thread until the database answers. Use ToListAsync,"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should refuse missing arguments")]
    public async Task Query_MissingArgument_Throws()
    {
        await using IOrmContext shop = _shop.CreateShop();

        Should.Throw<ArgumentNullException>(() => shop.Orders.Where((System.Linq.Expressions.Expression<Func<OrderEntity, bool>>)null!));
        Should.Throw<ArgumentNullException>(() => shop.Orders.OrderBy<OrderEntity, int>(null!));
        Should.Throw<ArgumentNullException>(() => shop.Orders.OrderBy(o => o.Id).ThenBy<OrderEntity, int>(null!));
        Should.Throw<ArgumentNullException>(() => shop.Orders.Select((System.Linq.Expressions.Expression<Func<OrderEntity, int>>)null!));
        Should.Throw<ArgumentNullException>(() => shop.Orders.Include((System.Linq.Expressions.Expression<Func<OrderEntity, CustomerEntity?>>)null!));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should stop when it is cancelled")]
    public async Task ToListAsync_Cancelled_Throws()
    {
        await using IOrmContext shop = _shop.CreateShop();

        await Should.ThrowAsync<OperationCanceledException>(async () => await shop.Orders.ToListAsync(new CancellationToken(canceled: true)));
        await Should.ThrowAsync<OperationCanceledException>(async () => await shop.Orders.CountAsync(new CancellationToken(canceled: true)));
        await Should.ThrowAsync<OperationCanceledException>(async () => await shop.Orders.AnyAsync(new CancellationToken(canceled: true)));
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            using CancellationTokenSource source = new();
            await foreach (OrderEntity _ in shop.Orders.AsAsyncEnumerable().WithCancellation(source.Token))
            {
                await source.CancelAsync();
            }
        });
    }

    private static async Task<string> FindAsync<T>(IQueryable<T> query) => ShopData.Name(await query.ToListAsync());

    private static void Refuse(Func<IQueryable> call, string text)
        => Should.Throw<NotSupportedException>(call).Message.ShouldEndWith($" cannot evaluate {text}. Load the entities first, and evaluate it on the results.");
}
