using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlListTests : ShopListTests, IClassFixture<ShopFixture>
{
    public SqlListTests(ShopFixture shop)
        : base(shop, "SQL")
    {
    }
}
