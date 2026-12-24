using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public sealed class ShopFixture : ShopData
{
    internal DocumentTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Statements;

    public override async Task InitializeAsync()
    {
        Database = await DocumentTestDatabase.CreateAsync(ShopContext.Documents);
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override ShopContext CreateShop() => new(Database.Client);
}
