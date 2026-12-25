using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentListTests : ShopListTests, IClassFixture<ShopFixture>
{
    public DocumentListTests(ShopFixture shop)
        : base(shop, "OQL")
    {
    }
}
