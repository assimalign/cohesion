using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentSelectTests : ShopSelectTests, IClassFixture<ShopFixture>
{
    public DocumentSelectTests(ShopFixture shop)
        : base(shop)
    {
    }
}
