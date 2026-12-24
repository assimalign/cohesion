using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlSelectTests : ShopSelectTests, IClassFixture<ShopFixture>
{
    public SqlSelectTests(ShopFixture shop)
        : base(shop)
    {
    }
}
