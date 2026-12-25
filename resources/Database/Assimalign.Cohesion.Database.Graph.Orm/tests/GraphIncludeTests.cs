using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphIncludeTests : ShopIncludeTests, IClassFixture<ShopFixture>
{
    public GraphIncludeTests(ShopFixture shop)
        : base(shop)
    {
    }
}
