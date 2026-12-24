using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentQueryTests : ShopQueryTests, IClassFixture<ShopFixture>
{
    public DocumentQueryTests(ShopFixture shop)
        : base(shop)
    {
    }
}
