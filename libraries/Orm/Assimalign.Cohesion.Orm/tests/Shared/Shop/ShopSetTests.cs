using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Checks how a set finds an entity, and that a context has one object for it. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopSetTests
{
    private readonly ShopData _shop;

    protected ShopSetTests(ShopData shop)
    {
        _shop = shop;
    }

    private List<string> Statements => _shop.Statements;

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should find an entity by its key")]
    public async Task FindAsync_StoredKey_ReturnsTheEntity()
    {
        await using IOrmContext shop = _shop.CreateShop();

        CustomerEntity? customer = await shop.Customers.FindAsync([new CustomerId(2)]);

        customer.ShouldNotBeNull();
        customer.Name.ShouldBe("Grace");
        ((string)customer.Email!.Value).ShouldBe("grace@example.org");
        customer.Home.ShouldBe(new Address("2 Navy Rd", null));
        customer.Level.ShouldBe(CustomerLevel.Silver);
        customer.Orders.ShouldBeNull();
        (await shop.Customers.FindAsync([new CustomerId(99)])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should find an entity whose key has a relationship by the key of the related entity")]
    public async Task FindAsync_RelationshipInKey_TakesTheRelatedKey()
    {
        await using IOrmContext shop = _shop.CreateShop();

        OrderLineEntity? line = await shop.Lines.FindAsync([10, 2]);

        line!.Quantity.ShouldBe(3);
        line.ProductSku.ShouldBe("PEN");
        line.Order.ShouldBeNull("FindAsync loads no relationship");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should find an entity that has the key of another one")]
    public async Task FindAsync_KeyOfAnotherEntity_ReturnsItsOwn()
    {
        await using IOrmContext shop = _shop.CreateShop();

        (await shop.Set<CustomerProfileEntity>().FindAsync([new CustomerId(1)]))!.Biography.ShouldBe("Wrote the first program.");
        (await shop.Set<CustomerProfileEntity>().FindAsync([new CustomerId(2)])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should not ask the database again for a loaded entity")]
    public async Task FindAsync_LoadedEntity_ReturnsItWithoutARequest()
    {
        await using IOrmContext shop = _shop.CreateShop();
        List<CustomerEntity> customers = await shop.Customers.ToListAsync();
        Statements.Clear();

        CustomerEntity? customer = await shop.Customers.FindAsync([new CustomerId(3)]);

        customer.ShouldBeSameAs(customers.Single(c => c.Name == "Linus"));
        Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should find an entity among the results of a query, with what it includes")]
    public async Task FindAsync_OnQuery_LooksInItsResults()
    {
        await using IOrmContext shop = _shop.CreateShop();
        IOrmEntitySet<OrderEntity> high = shop.Orders.Where(o => o.Total > 5).Include(o => o.Customer);
        IOrmEntitySet<OrderEntity> page = shop.Orders.OrderBy(o => o.Id).Take(2).Include(o => o.Lines);
        OrderEntity known = (await shop.Orders.FindAsync([10]))!;

        OrderEntity? found = await high.FindAsync([10]);

        found.ShouldBeSameAs(known);
        found!.Customer!.Name.ShouldBe("Ada");
        (await high.FindAsync([11])).ShouldBeNull("its total is lower");
        (await page.FindAsync([11]))!.Lines!.Count.ShouldBe(_shop.Orders.Single(o => o.Id == 11).Lines!.Count);
        (await page.FindAsync([12])).ShouldBeNull("the page ends before it");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should refuse a key of the wrong shape before anything is sent")]
    public async Task FindAsync_WrongKey_Throws()
    {
        await using IOrmContext shop = _shop.CreateShop();
        Statements.Clear();

        await RefuseAsync(async () => await shop.Customers.FindAsync([]), "The key of CustomerEntity has 1 part(s), not 0.");
        await RefuseAsync(async () => await shop.Lines.FindAsync([10]), "The key of OrderLineEntity has 2 part(s), not 1.");
        await RefuseAsync(async () => await shop.Customers.FindAsync([2]), "Part 1 of the key of CustomerEntity is a CustomerId, not a Int32.");
        await RefuseAsync(async () => await shop.Orders.FindAsync([10L]), "Part 1 of the key of OrderEntity is a Int32, not a Int64.");
        await RefuseAsync(async () => await shop.Orders.FindAsync([null!]), "Part 1 of the key of OrderEntity is a Int32, not a null.");
        await Should.ThrowAsync<ArgumentNullException>(async () => await shop.Orders.FindAsync(null!));

        Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should return the same object for a row in every result")]
    public async Task ToListAsync_RowInSeveralResults_ReturnsOneObject()
    {
        await using IOrmContext shop = _shop.CreateShop();

        CustomerEntity? found = await shop.Customers.FindAsync([new CustomerId(1)]);
        CustomerEntity? buyer = await shop.Orders.Where(o => o.Id == 10).Select(o => o.Customer).FirstOrDefaultAsync();
        CustomerEntity? included = (await shop.Orders.Where(o => o.Id == 11).Include(o => o.Customer).FirstOrDefaultAsync())!.Customer;

        buyer.ShouldBeSameAs(found);
        included.ShouldBeSameAs(found);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should keep the values of an entity that is loaded again")]
    public async Task ToListAsync_ChangedEntity_KeepsTheChange()
    {
        await using IOrmContext shop = _shop.CreateShop();
        CustomerEntity ada = (await shop.Customers.FindAsync([new CustomerId(1)]))!;
        ada.Name = "Augusta";

        List<CustomerEntity> gold = await shop.Customers.Where(c => c.Name == "Ada").ToListAsync();

        gold.ShouldHaveSingleItem().ShouldBeSameAs(ada);
        ada.Name.ShouldBe("Augusta");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Set: Should keep what was changed in a relationship that is loaded again")]
    public async Task Include_ChangedRelationship_KeepsTheChange()
    {
        await using IOrmContext shop = _shop.CreateShop();
        CustomerEntity ada = (await shop.Customers.Where(c => c.Name == "Ada").Include(c => c.Orders).FirstOrDefaultAsync())!;
        OrderEntity added = new() { Id = 100 };
        OrderEntity removed = ada.Orders!.Single(o => o.Id == 10);
        ada.Orders!.Remove(removed);
        ada.Orders.Add(added);
        CustomerEntity linus = (await shop.Customers.Where(c => c.Name == "Linus").Include(c => c.Referrer).FirstOrDefaultAsync())!;
        linus.Referrer = null;

        await shop.Customers.Include(c => c.Orders).Include(c => c.Referrer).ToListAsync();

        ShopData.Name(ada.Orders!).ShouldBe("Order 11, Order 100");
        linus.Referrer.ShouldBeNull();
    }

    private static async Task RefuseAsync(Func<Task> find, string message)
        => (await Should.ThrowAsync<ArgumentException>(find)).Message.ShouldStartWith(message);
}
