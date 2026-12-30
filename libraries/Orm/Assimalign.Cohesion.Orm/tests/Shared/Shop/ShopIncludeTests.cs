using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Checks how a query loads related entities. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopIncludeTests
{
    private readonly ShopData _shop;

    protected ShopIncludeTests(ShopData shop)
    {
        _shop = shop;
    }

    private List<string> Statements => _shop.Statements;

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load a reference in the same request")]
    public async Task Include_Reference_LoadsItInOneRequest()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<OrderEntity> orders = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Customer).ToListAsync();

        Statements.Count.ShouldBe(1);
        orders.Select(o => $"{o.Id} {o.Customer?.Name}").ShouldBe(["10 Ada", "11 Ada", "12 Grace", "13 ", "20  alan ", "21  alan "]);
        orders[1].Customer.ShouldBeSameAs(orders[0].Customer);
        orders[0].Customer!.Orders.ShouldBeNull("only the reference was loaded, not all orders of the customer");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load a collection, and set the way back")]
    public async Task Include_Collection_LoadsItInOneRequest()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id).Include(c => c.Orders).ToListAsync();

        Statements.Count.ShouldBe(1);
        customers.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 10, Order 11", "Order 12", "", "Order 20, Order 21", ""]);
        customers[0].Orders!.ShouldAllBe(o => o.Customer == customers[0]);
        customers[0].Referrer.ShouldBeNull("it was not included");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load relationships of relationships in one request")]
    public async Task Include_SeveralLevels_LoadsThemInOneRequest()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id)
            .Include(c => c.Profile)
            .Include(c => c.Referrer)
            .Include(c => c.Orders).ThenInclude(o => o.Lines).ThenInclude(l => l.Product).ThenInclude(p => p.Topics)
            .ToListAsync();

        Statements.Count.ShouldBe(1);
        customers.Select(c => c.Profile?.Age).ShouldBe([36, null, 54, null, 0]);
        customers.Select(c => c.Profile is null).ShouldBe([false, true, false, false, false], "the second customer has no value of a profile");
        customers.Select(c => c.Referrer?.Name).ShouldBe([null, "Ada", "Ada", "Grace", "Grace"]);
        customers.SelectMany(c => c.Orders!).SelectMany(o => o.Lines!).Select(l => $"{l.Order!.Id}/{l.Number} {l.Quantity} {l.Product!.Name}: {ShopData.Name(l.Product.Topics!)}")
            .ShouldBe(["10/1 1 Compilers: Reading, Writing", "10/2 3 Fountain pen: Writing", "11/1 1 Mug 100%: ", "12/1 2 Compilers: Reading, Writing"]);
        customers[1].Orders![0].Lines![0].Product.ShouldBeSameAs(customers[0].Orders![0].Lines![0].Product);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should filter, order and limit a collection for each entity")]
    public async Task Include_FilteredList_AppliesToEachEntity()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> highest = await shop.Customers.OrderBy(c => c.Id).Include(c => c.Orders!.OrderByDescending(o => o.Total).Take(1)).ToListAsync();
        await using IOrmContext other = _shop.CreateShop();
        List<CustomerEntity> rest = await other.Customers.OrderBy(c => c.Id).Include(c => c.Orders!.Where(o => o.Status != OrderStatus.Open).OrderBy(o => o.Id).Skip(1)).ToListAsync();

        highest.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 10", "Order 12", "", "Order 21", ""]);
        rest.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["", "", "", "Order 21", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should count the items of a page again after a filter")]
    public async Task Include_PageOfFilteredPage_CountsWhatIsLeft()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id)
            .Include(c => c.Orders!.OrderBy(o => o.Id).Skip(1).Where(o => o.Total > 0).Take(1)).ToListAsync();

        customers.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 11", "", "", "Order 21", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should filter a collection by what belongs to its items")]
    public async Task Include_FilterByACount_AppliesToEachItem()
    {
        await using IOrmContext shop = _shop.CreateShop();
        await using IOrmContext other = _shop.CreateShop();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id).Skip(1).Take(3)
            .Include(c => c.Orders!.Where(o => o.Lines!.Count < 1 || o.Id == 12).OrderByDescending(o => o.Customer!.Orders!.Count).ThenBy(o => o.Id).Take(1)).ToListAsync();
        List<CustomerEntity> known = await other.Customers.Where(c => c.Orders!.Count > 1 && c.Id == new CustomerId(1))
            .Include(c => c.Orders!.OrderBy(o => o.Lines!.Count).Skip(1)).ToListAsync();

        customers.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 12", "", "Order 20"]);
        known.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 10"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load a collection of the entity that an item leads back to")]
    public async Task Include_CollectionOnTheWayBack_LoadsIt()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id)
            .Include(c => c.Referred).ThenInclude(r => r.Referrer).ThenInclude(c => c.Orders!.OrderBy(o => o.Id)).ToListAsync();

        Statements.Count.ShouldBe(1);
        customers.Select(c => c.Referred!.Count).ShouldBe([2, 2, 0, 0, 0]);
        customers[0].Referred![0].Referrer.ShouldBeSameAs(customers[0]);
        customers.Select(c => c.Orders is null ? null : ShopData.Name(c.Orders)).ShouldBe(["Order 10, Order 11", "Order 12", null, null, null],
            "only the way back includes the orders, and it leads only to those who have referred somebody");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should filter a collection by the entity it belongs to")]
    public async Task Include_ConditionOnTheWayBack_IsEvaluated()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id)
            .Include(c => c.Orders!.Where(o => o.Customer!.Level == CustomerLevel.Gold && o.Lines!.Any()).OrderByDescending(o => o.Id)).ToListAsync();

        customers.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 11, Order 10", "", "", "", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load many-to-many relationships from both sides")]
    public async Task Include_ManyToMany_LoadsBothDirections()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<ProductEntity> products = await shop.Products.OrderBy(p => p.Sku).Include(p => p.Topics!.OrderByDescending(t => t.Id)).ToListAsync();
        products.Select(p => ShopData.Name(p.Topics!)).ShouldBe(["Writing, Reading", "", "Writing"]);
        products[0].Topics![0].Products.ShouldBeNull("the topic can have more products than these");
        List<TopicEntity> topics = await shop.Topics.OrderBy(t => t.Id).Include(t => t.Products!.Where(p => p.Weight < 1)).ToListAsync();

        topics.Select(t => ShopData.Name(t.Products!)).ShouldBe(["", "PEN", ""]);
        Statements.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should only load what belongs to the selected page")]
    public async Task Include_OnPage_LoadsWhatBelongsToIt()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> page = await shop.Customers.OrderByDescending(c => c.Name).Skip(1).Take(2).Include(c => c.Orders!.OrderBy(o => o.Id)).ToListAsync();

        page.Select(c => $"{c.Name}: {ShopData.Name(c.Orders!)}").ShouldBe(["Grace: Order 12", "Ada: Order 10, Order 11"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should send the same query from every place in it")]
    public async Task Include_AtAnyPlace_SendsTheSameQuery()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<CustomerEntity>[] queries =
        [
            shop.Customers.Include(c => c.Orders).ThenInclude(o => o.Lines).Where(c => c.Name != "Linus").OrderByDescending(c => c.Id).Skip(1).Take(3),
            shop.Customers.Where(c => c.Name != "Linus").Include(c => c.Orders).ThenInclude(o => o.Lines).OrderByDescending(c => c.Id).Skip(1).Take(3),
            shop.Customers.Where(c => c.Name != "Linus").OrderByDescending(c => c.Id).Include(c => c.Orders).ThenInclude(o => o.Lines).Skip(1).Take(3),
            shop.Customers.Where(c => c.Name != "Linus").OrderByDescending(c => c.Id).Skip(1).Take(3).Include(c => c.Orders).ThenInclude(o => o.Lines)
        ];
        Statements.Clear();

        foreach (IQueryable<CustomerEntity> query in queries)
        {
            List<CustomerEntity> customers = await query.ToListAsync();
            customers.Select(c => $"{c.Name}: {string.Join(", ", c.Orders!.Select(o => o.Lines!.Count))}").ShouldBe([" alan : 0, 0", "Grace: 1", "Ada: 2, 1"]);
        }

        Statements.Count.ShouldBe(4);
        Statements.Distinct().ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load a relationship once when two others follow it")]
    public async Task Include_SameRelationshipTwice_LoadsItOnce()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        CustomerEntity? customer = await shop.Customers.Where(c => c.Name == "Ada")
            .Include(c => c.Orders!.Where(o => o.Status == OrderStatus.Paid)).ThenInclude(o => o.Lines!.OrderBy(l => l.Number))
            .Include(c => c.Orders).ThenInclude(o => o.Lines).ThenInclude(l => l.Product)
            .Include(c => c.Orders).ThenInclude(o => o.Customer).ThenInclude(c => c.Profile).FirstOrDefaultAsync();

        customer!.Orders!.ShouldHaveSingleItem().Lines!.Select(l => $"{l.Order!.Id}/{l.Number} {l.Product!.Sku}").ShouldBe(["10/1 BOOK", "10/2 PEN"]);
        customer.Profile!.Age.ShouldBe(36, "the way back from the order leads to it");
        await shop.Customers.Include(c => c.Orders).ThenInclude(o => o.Lines).ToListAsync();
        await shop.Customers.Include(c => c.Orders).Include(c => c.Orders).ThenInclude(o => o.Lines).Include(c => c.Orders).ToListAsync();
        Statements.Count.ShouldBe(3);
        Statements[2].ShouldBe(Statements[1]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load every relationship on a path")]
    public async Task Include_Path_LoadsEachRelationship()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<OrderEntity> orders = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Customer!.Referrer).ToListAsync();
        OrderLineEntity? line = await shop.Lines.Where(l => l.Order!.Id == 12)
            .Include(l => l.Order!.Customer!.Orders!.OrderByDescending(o => o.Id)).ThenInclude(o => o.Customer!.Profile).FirstOrDefaultAsync();

        Statements.Count.ShouldBe(2);
        orders.Select(o => $"{o.Customer?.Name}, {o.Customer?.Referrer?.Name}").ShouldBe(["Ada, ", "Ada, ", "Grace, Ada", ", ", " alan , Grace", " alan , Grace"]);
        line!.Order!.Customer!.Orders!.ShouldHaveSingleItem().ShouldBeSameAs(line.Order);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should read the variables of a filter when the query is sent")]
    public async Task Include_VariablesInFilter_AreReadWhenTheQueryIsSent()
    {
        decimal minimum = 100;
        int count = -1;
        string[] roles = [];
        await using IOrmContext shop = _shop.CreateShop();
        IQueryable<CustomerEntity> query = shop.Customers.Where(c => c.Name == "Ada")
            .Include(c => c.Orders!.Where(o => o.Total > minimum || roles.Contains("admin")).OrderBy(o => o.Id).Skip(-1).Take(count));

        minimum = 1;
        (await query.FirstOrDefaultAsync())!.Orders.ShouldBeEmpty("as in C#, a negative number takes nothing");
        count = 1;
        ShopData.Name((await query.FirstOrDefaultAsync())!.Orders!).ShouldBe("Order 10");
        count = 5;
        ShopData.Name((await query.FirstOrDefaultAsync())!.Orders!).ShouldBe("Order 10, Order 11");
        minimum = 20;
        ShopData.Name((await query.FirstOrDefaultAsync())!.Orders!).ShouldBe("Order 10");
        roles = ["admin"];
        ShopData.Name((await query.FirstOrDefaultAsync())!.Orders!).ShouldBe("Order 10, Order 11");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should only be used when the result has the entity")]
    public async Task Include_FollowedBySelect_LoadsOnlyForReturnedEntities()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<int> ids = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Customer).Select(o => o.Id).ToListAsync();
        var orders = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Customer).Select(o => new { Order = o, o.Id }).ToListAsync();

        ids.ShouldBe([10, 11, 12, 13, 20, 21]);
        Statements[0].ShouldNotContain("Customer", Case.Insensitive);
        orders.Select(x => x.Order.Customer?.Name).ShouldBe(["Ada", "Ada", "Grace", null, " alan ", " alan "]);
        Should.Throw<NotSupportedException>(() => shop.Orders.Select(o => o.Customer!).Include(c => c.Orders));
        Should.Throw<NotSupportedException>(() => shop.Customers.Select(c => c.Referrer!).Include(c => c.Orders));
        Should.Throw<NotSupportedException>(() => shop.Customers.Select(c => c.Referrer!).Where(c => c.Name == "Ada").Include(c => c.Orders));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should refuse an invalid declaration before anything is sent")]
    public async Task Include_InvalidDeclaration_Refuses()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Range range = 1..2;

        Refuse(() => shop.Orders.Include(o => o),
            "o cannot be included. Name a relationship of OrderEntity, and call nothing but Where, OrderBy, ThenBy, Skip and Take on a list.");
        Refuse(() => shop.Orders.Where(o => o.Total > 1).Include(o => o), "o cannot be included.");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Where(o => o.Total > 1).ToList()),
            "c.Orders.Where(o => (o.Total > 1)).ToList() cannot be included. Name a relationship of CustomerEntity, and call nothing but");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Distinct().Take(1)), "c.Orders.Distinct().Take(1) cannot be included.");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Where((o, i) => i > 0)), "c.Orders.Where((o, i) => (i > 0)) cannot be included.");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Take(range)), "c.Orders.Take(");
        Refuse(() => shop.Customers.Include(c => c.Orders).ThenInclude(o => o.Lines!.Reverse<OrderLineEntity>()),
            "o.Lines.Reverse() cannot be included. Name a relationship of OrderEntity,");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Where(o => o.Note == c.Name)),
            "c.Orders.Where(o => (o.Note == c.Name)) uses c in the filter. A filter can only use the items of the list, and what their properties lead to.");
        Refuse(() => shop.Customers.Include(c => c.Orders!.OrderBy(o => o.Id).Take(c.Id.Value)), "c.Orders.OrderBy(o => o.Id).Take(c.Id.Value) uses c in the filter.");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Take(1)).ThenInclude(o => o.Lines).Include(c => c.Orders!.Where(o => o.Total > 1)),
            "CustomerEntity.Orders already has a filter, and a list is loaded only once. Filter it in one Include, and name the property alone in the others.");
        shop.Customers.Include(c => c.Orders!.Take(1)).Include(c => c.Referrer).ThenInclude(r => r.Orders!.Take(2))
            .ShouldNotBeNull("another path leads to a list of its own");
    }

    private static void Refuse(Action include, string message) => Should.Throw<ArgumentException>(include).Message.ShouldStartWith(message);
}
