using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphSelectTests : ShopSelectTests, IClassFixture<ShopFixture>
{
    public GraphSelectTests(ShopFixture shop)
        : base(shop)
    {
    }
}
