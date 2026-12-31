using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlConditionTests : ShopConditionTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;
    private readonly string _gold = "Gold";

    public SqlConditionTests(ShopFixture shop)
        : base(shop, "SQL")
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should compare the name of an enum that is stored by its name as C# does")]
    public Task Where_EnumName_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Level.ToString() == _gold,
            c => c.Level.ToString() + "!" == "Gold!");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should refuse to order an enum that is stored by its name")]
    public async Task Where_OrderOfEnumNames_Refuses()
    {
        await RefuseAsync(shop => shop.Customers.Where(c => c.Level > CustomerLevel.Basic), "(Convert(entity.Level, Int32) > 0) orders");
        await RefuseAsync(shop => shop.Customers.Where(c => c.Referred!.Max(r => r.Level) == CustomerLevel.Gold), "item.Level orders");
        await RefuseAsync(shop => shop.Customers.OrderBy(c => c.Level), "entity.Level orders");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should refuse to calculate with an enum that is stored by its name")]
    public async Task Where_SumOrAverageOfEnumNames_Refuses()
    {
        await using ShopContext shop = _shop.CreateShop();

        foreach (Expression<Func<CustomerEntity, bool>> condition in (Expression<Func<CustomerEntity, bool>>[])[
            c => c.Referred!.Sum(r => (int)r.Level) > 1, c => c.Referred!.Average(r => (int)r.Level) > 1])
        {
            NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await shop.Customers.Where(condition).ToListAsync());

            error.Message.ShouldStartWith("SQL cannot evaluate Convert(item.Level, Int32).");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should compare the flags of an enum as C# does")]
    public Task Where_Flags_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders,
            o => o.Status.HasFlag(OrderStatus.Paid),
            o => (o.Status & OrderStatus.Shipped) != 0);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should trim a text and find a place in it as C# does")]
    public async Task Where_TrimAndIndexOf_FindsWhatCSharpFinds()
    {
        await _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers, c => c.Name.Trim() == "alan", c => c.Name.IndexOf("a") == 1);
        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders, o => o.Note!.Trim() == "x");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should write a number into a text, and trim one end as C# does")]
    public Task Where_NumberInText_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Name + c.Id.Value == "Ada1",
            c => $"{c.Id.Value}: {c.Name}" == "2: Grace",
            c => c.Id.Value.ToString() == "3",
            c => c.Name.TrimStart() == "alan ",
            c => c.Name.TrimEnd() == " alan");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Condition: Should compare the collection of a related entity with the entity itself as C# does")]
    public async Task Where_CollectionOfARelatedEntity_FindsWhatCSharpFinds()
    {
        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders, o => o.Customer!.Orders!.Any(x => x.Total > o.Total));
        await _shop.CompareAsync(shop => shop.Products.OrderBy(p => p.Sku), _shop.Products, p => p.Topics!.Any(t => t.Products!.Any(q => q.Weight < p.Weight)));
    }

    private async Task RefuseAsync(Func<IOrmContext, IQueryable<CustomerEntity>> query, string message)
    {
        await using ShopContext shop = _shop.CreateShop();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await query(shop).ToListAsync());

        error.Message.ShouldBe($"{message} an enum that is stored by its name, and SQL would compare the names. Store the enum as a number, or compare it with ==.");
    }
}
