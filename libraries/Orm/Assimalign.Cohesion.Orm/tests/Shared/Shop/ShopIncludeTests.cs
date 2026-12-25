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
            .Include(c => c.Orders, o => o.Include(o => o.Lines, l => l.Include(l => l.Product, p => p.Include(p => p.Topics))))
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
    public async Task Include_NestedQuery_AppliesToEachEntity()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> highest = await shop.Customers.OrderBy(c => c.Id).Include(c => c.Orders, o => o.OrderByDescending(o => o.Total).Take(1)).ToListAsync();
        await using IOrmContext other = _shop.CreateShop();
        List<CustomerEntity> rest = await other.Customers.OrderBy(c => c.Id).Include(c => c.Orders, o => o.Where(o => o.Status != OrderStatus.Open).OrderBy(o => o.Id).Skip(1)).ToListAsync();

        highest.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 10", "Order 12", "", "Order 21", ""]);
        rest.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["", "", "", "Order 21", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should count the items of a page again after a filter")]
    public async Task Include_PageOfFilteredPage_CountsWhatIsLeft()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id)
            .Include(c => c.Orders, o => o.OrderBy(o => o.Id).Skip(1).Where(o => o.Total > 0).Take(1)).ToListAsync();

        customers.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 11", "", "", "Order 21", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load a collection of the entity that an item leads back to")]
    public async Task Include_CollectionOnTheWayBack_LoadsIt()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<CustomerEntity> customers = await shop.Customers.OrderBy(c => c.Id)
            .Include(c => c.Referred, r => r.Include(r => r.Referrer, c => c.Include(c => c.Orders, o => o.OrderBy(o => o.Id)))).ToListAsync();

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
            .Include(c => c.Orders, o => o.Where(o => o.Customer!.Level == CustomerLevel.Gold && o.Lines!.Any()).OrderByDescending(o => o.Id)).ToListAsync();

        customers.Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 11, Order 10", "", "", "", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should load many-to-many relationships from both sides")]
    public async Task Include_ManyToMany_LoadsBothDirections()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        List<ProductEntity> products = await shop.Products.OrderBy(p => p.Sku).Include(p => p.Topics, t => t.OrderByDescending(t => t.Id)).ToListAsync();
        products.Select(p => ShopData.Name(p.Topics!)).ShouldBe(["Writing, Reading", "", "Writing"]);
        products[0].Topics![0].Products.ShouldBeNull("the topic can have more products than these");
        List<TopicEntity> topics = await shop.Topics.OrderBy(t => t.Id).Include(t => t.Products, p => p.Where(p => p.Weight < 1)).ToListAsync();

        topics.Select(t => ShopData.Name(t.Products!)).ShouldBe(["", "PEN", ""]);
        Statements.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should only load what belongs to the selected page")]
    public async Task Include_OnPage_LoadsWhatBelongsToIt()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity> page = await shop.Customers.OrderByDescending(c => c.Name).Skip(1).Take(2).Include(c => c.Orders, o => o.OrderBy(o => o.Id)).ToListAsync();

        page.Select(c => $"{c.Name}: {ShopData.Name(c.Orders!)}").ShouldBe(["Grace: Order 12", "Ada: Order 10, Order 11"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should combine two declarations for one relationship")]
    public async Task Include_SameRelationshipTwice_LoadsBoth()
    {
        await using IOrmContext shop = _shop.CreateShop();

        CustomerEntity? customer = await shop.Customers.Where(c => c.Name == "Ada").Include(c => c.Orders)
            .Include(c => c.Orders, o => o.Include(o => o.Lines)).FirstOrDefaultAsync();

        customer!.Orders!.Select(o => $"{o.Id}: {o.Lines!.Count}").ShouldBe(["10: 2", "11: 1"]);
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
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Include: Should refuse an invalid declaration before anything is sent")]
    public async Task Include_InvalidDeclaration_Refuses()
    {
        await using IOrmContext shop = _shop.CreateShop();

        Should.Throw<InvalidOperationException>(() => shop.Orders.Select(o => o.Customer!).Include(c => c.Orders))
            .Message.ShouldBe("Include(c.Orders) has to come before Select.");
        Refuse(() => shop.Orders.Include(o => o.Customer!.Referrer),
            "o.Customer.Referrer is not a relationship of OrderEntity. Name the property alone, and filter in the nested query.");
        Refuse(() => shop.Customers.Include(c => c.Orders!.Where(o => o.Total > 1)),
            "c.Orders.Where(o => (o.Total > 1)) is not a relationship of CustomerEntity. Name the property alone, and filter in the nested query.");
        Refuse(() => shop.Customers.Include(c => c.Orders, o => o.Select(o => o)),
            "The nested query of CustomerEntity.Orders has to continue the query that it receives, and it cannot use Select.");
        Refuse(() => shop.Customers.Include(c => c.Orders, _ => null!),
            "The nested query of CustomerEntity.Orders has to continue the query that it receives, and it cannot use Select.");
        Refuse(() => shop.Orders.Include(o => o.Customer, c => c.Where(c => c.Name == "Ada")),
            "OrderEntity.Customer leads to one entity, so its nested query can only use Include.");
    }

    private static void Refuse(Action include, string message) => Should.Throw<ArgumentException>(include).Message.ShouldStartWith(message);
}
