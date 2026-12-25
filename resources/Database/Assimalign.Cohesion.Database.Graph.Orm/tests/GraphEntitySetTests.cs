using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphEntitySetTests : ShopSetTests, IClassFixture<ShopFixture>
{
    public GraphEntitySetTests(ShopFixture shop)
        : base(shop)
    {
    }
}
