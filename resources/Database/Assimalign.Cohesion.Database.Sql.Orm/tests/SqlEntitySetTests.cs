using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlEntitySetTests : ShopSetTests, IClassFixture<ShopFixture>
{
    public SqlEntitySetTests(ShopFixture shop)
        : base(shop)
    {
    }
}
