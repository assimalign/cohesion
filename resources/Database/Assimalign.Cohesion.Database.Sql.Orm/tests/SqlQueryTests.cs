using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlQueryTests : ShopQueryTests, IClassFixture<ShopFixture>
{
    public SqlQueryTests(ShopFixture shop)
        : base(shop)
    {
    }
}
