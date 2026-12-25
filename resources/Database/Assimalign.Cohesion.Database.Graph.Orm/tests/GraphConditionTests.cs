using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphConditionTests : ShopConditionTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public GraphConditionTests(ShopFixture shop)
        : base(shop, "GQL")
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Condition: Should write a number into a text as C# does")]
    public Task Where_NumberInText_FindsWhatCSharpFinds()
        => _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers,
            c => c.Name + c.Id.Value == "Ada1",
            c => $"{c.Id.Value}: {c.Name}" == "2: Grace",
            c => c.Id.Value.ToString() == "3");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Condition: Should compare the collection of a related entity with the entity itself as C# does")]
    public async Task Where_CollectionOfARelatedEntity_FindsWhatCSharpFinds()
    {
        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders, o => o.Customer!.Orders!.Any(x => x.Total > o.Total));
        await _shop.CompareAsync(shop => shop.Products.OrderBy(p => p.Sku), _shop.Products, p => p.Topics!.Any(t => t.Products!.Any(q => q.Weight < p.Weight)));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Condition: Should refuse what other databases can evaluate and GQL cannot")]
    public async Task Where_ConditionThatGqlLacks_Refuses()
    {
        await RefuseAsync<CustomerEntity>(c => c.Name.Trim() == "alan", "entity.Name.Trim()");
        await RefuseAsync<CustomerEntity>(c => c.Name.TrimStart() == "alan ", "entity.Name.TrimStart()");
        await RefuseAsync<CustomerEntity>(c => c.Name.TrimEnd() == " alan", "entity.Name.TrimEnd()");
        await RefuseAsync<CustomerEntity>(c => c.Name.IndexOf("a") == 1, "entity.Name.IndexOf(\"a\")");
        await RefuseAsync<OrderEntity>(o => o.Status.HasFlag(OrderStatus.Paid), "entity.Status.HasFlag(Convert(Paid, Enum))");
        await RefuseAsync<OrderEntity>(o => (o.Status & OrderStatus.Shipped) != 0, "(Convert(entity.Status, Int32) & 2)");
    }

    private async Task RefuseAsync<T>(Expression<Func<T, bool>> condition, string part)
        where T : class, IOrmEntity<T>
    {
        await using ShopContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await shop.Set<T>().Where(condition).ToListAsync());

        error.Message.ShouldBe($"GQL cannot evaluate {part}. Load the entities first, and evaluate it on the results.");
        _shop.Statements.ShouldBeEmpty();
    }
}
