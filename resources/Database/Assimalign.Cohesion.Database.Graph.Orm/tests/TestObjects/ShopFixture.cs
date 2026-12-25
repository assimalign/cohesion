using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public sealed class ShopFixture : ShopData
{
    private const string tab = "\t";

    // Spaces, wildcards, letters in both cases, empty texts and negative amounts, where the database and C# could differ.
    private const string statement = $$"""
        MATCH (grace:Customer {id: 2})
        INSERT (small:Customer {id: 4, name: ' alan ', email: 'alan@example.org', homeStreet: '1 Main St', level: 2})-[:REFERRER]->(grace),
            (large:Customer {id: 5, name: 'ALAN', email: '100%@example.org', homeStreet: 'Main_St 3', homeCity: 'Lon%don', level: 1})-[:REFERRER]->(grace),
            (small)-[:PROFILE]->(:CustomerProfile {id: 4, biography: ''}), (large)-[:PROFILE]->(:CustomerProfile {id: 5, age: 0}),
            (small)-[:ORDERS]->(:"Order" {id: 20, status: 1, total: CAST(-7.25 AS DECIMAL), placedAt: '2025-12-31T23:59:59.0000000Z', shippedAt: '2026-01-01T01:00:00.0000000Z', note: ''}),
            (small)-[:ORDERS]->(:"Order" {id: 21, status: 2, total: CAST(7.5 AS DECIMAL), placedAt: '2026-02-01T12:00:00.0000000Z', shippedAt: '2026-02-02T01:00:00.0000000Z', note: ' {{tab}}x'})
        """;

    internal GraphTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Statements;

    public override async Task InitializeAsync()
    {
        Database = await GraphTestDatabase.CreateAsync([.. ShopContext.Statements, statement]);
        await base.InitializeAsync();
    }

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override ShopContext CreateShop() => new(Database.Client);
}
