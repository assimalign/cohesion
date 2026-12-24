using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Checks how a context lives next to others and beside its client. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopContextTests
{
    private readonly ShopData _shop;

    protected ShopContextTests(ShopData shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Context: Should run several queries at the same time")]
    public async Task ToListAsync_InParallel_ShareTheEntities()
    {
        await using IOrmContext shop = _shop.CreateShop();

        List<CustomerEntity>[] results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Task.Run(async () => await shop.Customers.OrderBy(c => c.Id).Include(c => c.Orders, o => o.Include(o => o.Lines)).ToListAsync())));

        results.ShouldAllBe(result => result.SequenceEqual(results[0]));
        results[0].Select(c => ShopData.Name(c.Orders!)).ShouldBe(["Order 10, Order 11", "Order 12", "", "Order 20, Order 21", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Context: Should leave the client open when it is disposed")]
    public async Task DisposeAsync_Twice_OnlyEndsTheContext()
    {
        IOrmContext shop = _shop.CreateShop();
        IOrmQuery<CustomerEntity> query = shop.Customers.Where(c => c.Name == "Ada");

        await shop.DisposeAsync();
        await shop.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(async () => await query.ToListAsync());
        await using IOrmContext next = _shop.CreateShop();
        (await next.Customers.Where(c => c.Name == "Ada").ToListAsync()).Count.ShouldBe(1);
    }
}
