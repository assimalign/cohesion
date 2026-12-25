using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentIncludeTests : ShopIncludeTests, IClassFixture<ShopFixture>
{
    public DocumentIncludeTests(ShopFixture shop)
        : base(shop)
    {
    }
}
