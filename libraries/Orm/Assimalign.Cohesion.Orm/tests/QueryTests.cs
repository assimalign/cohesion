using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public sealed class QueryTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should bind query expressions and projections to the database operators")]
    public async Task Select_WithQuerySyntax_ShouldCallTheDeclaredOperatorsAsync()
    {
        List<string> calls = [];
        IOrmQuery<CartItemEntity> items = new RecordingQuery<CartItemEntity>(calls);

        IOrmQuery<string> names = from item in items
                                  where item.Quantity > 0
                                  orderby item.Quantity descending, item.Sku
                                  select item.Sku;
        await names.Skip(2).Take(3).ToListAsync(CancellationToken.None);

        calls.ShouldBe(["Where", "OrderByDescending", "ThenBy", "Select", "Skip", "Take", "ToListAsync"]);
        items.ShouldNotBeAssignableTo<IQueryable<CartItemEntity>>();
        items.ShouldNotBeAssignableTo<IAsyncEnumerable<CartItemEntity>>();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should choose the include for a single entity, a list and a read-only list")]
    public async Task Include_WithSingleAndLists_ShouldChooseTheMatchingOverloadAsync()
    {
        List<string> calls = [];
        IOrmNavigationQuery<GroupEntity> groups = new RecordingQuery<GroupEntity>(calls);

        List<GroupEntity> found = await groups
            .Include(g => g.Leader)
            .Include(g => g.Guests).ThenInclude(p => p.Groups).ThenInclude(g => g.Deputy)
            .Include(g => g.Members!.Where(p => p.Id != 0).OrderBy(p => p.Id).ThenByDescending(p => p.Id).Take(5)).ThenInclude(p => p.Current)
            .ToListAsync(CancellationToken.None);

        found.ShouldBeEmpty("the query still returns groups, and the included classes only say what else to load");
        calls.ShouldBe(["One PeerEntity", "Many PeerEntity", "Then many GroupEntity", "Then one PeerEntity", "Many PeerEntity", "Then one GroupEntity",
            "ToListAsync"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should allow an include after every operator that keeps the entity")]
    public async Task Include_AfterOtherOperators_ShouldBindAsync()
    {
        List<string> calls = [];
        IOrmNavigationQuery<CartItemEntity> items = new RecordingQuery<CartItemEntity>(calls);

        IOrmNavigationQuery<CartItemEntity> query = from item in items where item.Quantity > 0 orderby item.Sku select item;
        await query.ThenBy(i => i.Quantity).Skip(1).Take(2).Include(i => i.Cart).OrderByDescending(i => i.Sku).ThenByDescending(i => i.Quantity)
            .Include(i => i.Cart).Where(i => i.Sku != "").FirstOrDefaultAsync(CancellationToken.None);

        calls.ShouldBe(["Where", "OrderBy", "ThenBy", "Skip", "Take", "One CartEntity", "OrderByDescending", "ThenByDescending", "One CartEntity", "Where",
            "FirstOrDefaultAsync"]);
    }
}
