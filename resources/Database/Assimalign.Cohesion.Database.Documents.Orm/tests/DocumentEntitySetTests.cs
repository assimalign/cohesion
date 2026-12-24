using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentEntitySetTests : ShopSetTests, IClassFixture<ShopFixture>
{
    public DocumentEntitySetTests(ShopFixture shop)
        : base(shop)
    {
    }
}
