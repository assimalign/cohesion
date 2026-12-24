using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentConditionTests : ShopConditionTests, IClassFixture<ShopFixture>
{
    public DocumentConditionTests(ShopFixture shop)
        : base(shop, "OQL")
    {
    }
}
