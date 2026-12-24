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

    [Fact(DisplayName = "Cohesion Test [Orm] - Query: Should choose the single, list and read-only list includes")]
    public async Task Include_WithNestedQueries_ShouldChooseTheMatchingOverloadAsync()
    {
        List<string> calls = [];
        IOrmQuery<GroupEntity> groups = new RecordingQuery<GroupEntity>(calls);

        IOrmQuery<CartItemEntity> items = new RecordingQuery<CartItemEntity>(calls);
        items.Include(i => i.Cart, cart => cart.Include(c => c.Items));
        var result = groups.Include(g => g.Guests)
            .Include(g => g.Members, members => members.Where(p => p.Id != 0).OrderBy(p => p.Id).ThenByDescending(p => p.Id).Take(5));
        await result.FirstOrDefaultAsync(CancellationToken.None);

        calls.ShouldBe(["One CartEntity", "Many CartItemEntity", "Many PeerEntity", "Many PeerEntity",
            "Where", "OrderBy", "ThenByDescending", "Take", "FirstOrDefaultAsync"]);
    }
}
