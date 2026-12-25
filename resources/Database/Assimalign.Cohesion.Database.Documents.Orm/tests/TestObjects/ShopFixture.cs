using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public sealed class ShopFixture : ShopData
{
    // Spaces, wildcards, letters in both cases, empty texts and negative amounts, where the database and C# could differ.
    private const string documents = """
        {
            "customers": {
                "4": { "id": 4, "name": " alan ", "email": "alan@example.org", "home": { "street": "1 Main St" }, "level": 2, "referrerId": "2" },
                "5": { "id": 5, "name": "ALAN", "email": "100%@example.org", "home": { "street": "Main_St 3", "city": "Lon%don" }, "level": 1, "referrerId": "2" }
            },
            "profiles": {
                "4": { "id": "4", "biography": "", "age": null },
                "5": { "id": "5", "biography": null, "age": 0 }
            },
            "orders": {
                "20": { "id": 20, "status": 1, "total": -7.25, "placedAt": "2025-12-31T23:59:59.0000000Z", "shippedAt": "2026-01-01T01:00:00.0000000Z", "note": "", "customerId": "4" },
                "21": { "id": 21, "status": 2, "total": 7.5, "placedAt": "2026-02-01T12:00:00.0000000Z", "shippedAt": "2026-02-02T01:00:00.0000000Z", "note": " \tx", "customerId": "4" }
            }
        }
        """;

    internal DocumentTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Statements;

    public override async Task InitializeAsync()
    {
        Database = await DocumentTestDatabase.CreateAsync(ShopContext.Documents, documents);
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override ShopContext CreateShop() => new(Database.Client);
}
