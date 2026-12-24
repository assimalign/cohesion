using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class ShopFixture : ShopData
{
    // Spaces, wildcards, letters in both cases, empty texts and negative amounts, where SQL and C# could differ.
    private const string rows = """
        INSERT INTO "Customer" VALUES (4, ' alan ', 'alan@example.org', '1 Main St', NULL, 'Gold', 2, '', NULL),
            (5, 'ALAN', '100%@example.org', 'Main_St 3', 'Lon%don', 'Silver', 2, NULL, 0);
        INSERT INTO "Order" VALUES (20, 1, -7.25, TIMESTAMP '2025-12-31 23:59:59', TIMESTAMPTZ '2026-01-01 01:00:00+00:00', '', 4),
            (21, 2, 7.50, TIMESTAMP '2026-02-01 12:00:00', TIMESTAMPTZ '2026-02-02 01:00:00+00:00', ' 	x', 4);
        """;

    internal SqlTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Statements;

    public override async Task InitializeAsync()
    {
        Database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows, rows);
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override ShopContext CreateShop() => new(Database.Client);
}
