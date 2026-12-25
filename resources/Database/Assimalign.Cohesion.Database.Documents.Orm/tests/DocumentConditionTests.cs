using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentConditionTests : ShopConditionTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public DocumentConditionTests(ShopFixture shop)
        : base(shop, "OQL")
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Condition: Should trim a text and find a place in it as C# does")]
    public async Task Where_TrimAndIndexOf_FindsWhatCSharpFinds()
    {
        await _shop.CompareAsync(shop => shop.Customers.OrderBy(c => c.Id), _shop.Customers, c => c.Name.Trim() == "alan", c => c.Name.IndexOf("a") == 1);
        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders, o => o.Note!.Trim() == "x");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Condition: Should refuse what other databases can evaluate and OQL cannot")]
    public async Task Where_ConditionThatOqlLacks_Refuses()
    {
        await RefuseAsync<CustomerEntity>(c => c.Name + c.Id.Value == "Ada1", "(entity.Name + Convert(entity.Id.Value, Object))");
        await RefuseAsync<CustomerEntity>(c => c.Id.Value.ToString() == "3", "entity.Id.Value.ToString()");
        await RefuseAsync<CustomerEntity>(c => c.Name.TrimStart() == "alan ", "entity.Name.TrimStart()");
        await RefuseAsync<CustomerEntity>(c => c.Name.TrimEnd() == " alan", "entity.Name.TrimEnd()");
        await RefuseAsync<OrderEntity>(o => o.Status.HasFlag(OrderStatus.Paid), "entity.Status.HasFlag(Convert(Paid, Enum))");
        await RefuseAsync<OrderEntity>(o => (o.Status & OrderStatus.Shipped) != 0, "(Convert(entity.Status, Int32) & 2)");
        // The items would have to know the entity around them, and OQL would read all of them again for each one.
        await RefuseAsync<OrderEntity>(o => o.Customer!.Orders!.Any(x => x.Total > o.Total), "entity.Customer.Orders.Any(x => (x.Total > entity.Total))");
        await RefuseAsync<ProductEntity>(p => p.Topics!.Any(t => t.Products!.Any(q => q.Weight < p.Weight)), "entity.Topics.Any(t => t.Products.Any(q => (q.Weight < entity.Weight)))");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Condition: Should refuse to order a reference to a number, because a document has it as a text")]
    public async Task OrderBy_ReferenceToNumber_Refuses()
    {
        await using ShopContext shop = _shop.CreateShop();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await shop.Set<CustomerProfileEntity>().OrderBy(p => p.Id).ToListAsync());

        error.Message.ShouldBe("entity.Id orders a reference, and a document has it as a text. Use the key of the related entity, such as Author.Id.");
        ShopData.Name(await shop.Set<CustomerProfileEntity>().OrderByDescending(p => p.Customer!.Id).ToListAsync()).ShouldBe("Profile 5, Profile 4, Profile 3, Profile 1");
    }

    private async Task RefuseAsync<T>(Expression<Func<T, bool>> condition, string part)
        where T : class, IOrmEntity<T>
    {
        await using ShopContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await shop.Set<T>().Where(condition).ToListAsync());

        error.Message.ShouldBe($"OQL cannot evaluate {part}. Load the entities first, and evaluate it on the results.");
        _shop.Statements.ShouldBeEmpty();
    }
}
