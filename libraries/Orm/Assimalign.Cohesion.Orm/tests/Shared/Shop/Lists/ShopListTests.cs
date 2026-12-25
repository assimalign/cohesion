using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Compares what a database finds in a stored list with what C# finds. The class with the tests of a database derives from it.
/// </summary>
public abstract class ShopListTests
{
    private readonly ShopData _shop;
    private readonly string _language;

    protected ShopListTests(ShopData shop, string language)
    {
        _shop = shop;
        _language = language;
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should search in a list as C# does")]
    public async Task Where_List_FindsWhatCSharpFinds()
    {
        await _shop.CompareAsync(shop => shop.Products.OrderBy(p => p.Sku), _shop.Products,
            p => p.Labels.Contains("used"),
            p => p.Labels.Count == 0,
            p => p.Labels.Any());
        await _shop.CompareAsync(shop => shop.Orders.OrderBy(o => o.Id), _shop.Orders, o => o.Lines!.Any(l => l.Product!.Labels.Contains("used")));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should return a list as the result")]
    public async Task Select_List_ReturnsIt()
    {
        await using IOrmContext shop = _shop.CreateShop();

        (await shop.Products.OrderBy(p => p.Sku).Select(p => p.Labels).ToListAsync()).ShouldBe([["paper", "used"], ["blue"], []]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - List: Should refuse to look for one item by its place, and send nothing")]
    public async Task Where_ItemOfAList_Refuses()
    {
        await using IOrmContext shop = _shop.CreateShop();
        _shop.Statements.Clear();

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await shop.Products.Where(p => p.Labels[0] == "blue").ToListAsync());

        error.Message.ShouldStartWith($"{_language} cannot evaluate entity.Labels.get_Item(0).");
        _shop.Statements.ShouldBeEmpty();
    }
}
