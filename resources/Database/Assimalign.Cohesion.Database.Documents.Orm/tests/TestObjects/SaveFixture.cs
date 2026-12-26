using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public sealed class SaveFixture : SaveData
{
    internal DocumentTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Statements;

    internal override Action<string>? Sending { get => Database.Sending; set => Database.Sending = value; }

    public override async Task InitializeAsync()
    {
        Database = await DocumentTestDatabase.CreateAsync(ShopContext.Documents, CrewContext.Documents, PersonContext.Documents, DraftContext.Documents, """{ "samples": {} }""");
        await Database.ExecuteAsync("CREATE UNIQUE INDEX crewName ON crews (name)");
        await Database.ExecuteAsync("CREATE UNIQUE INDEX badgeMember ON badges (memberId)");
    }

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override ShopContext CreateShop() => new(Database.Client);

    internal override CrewContext CreateCrews() => new(Database.Client);

    internal override PersonContext CreatePeople() => new(Database.Client);

    internal override SampleContext CreateSamples() => new(Database.Client);

    internal override DraftContext CreateDrafts() => new(Database.Client);

    internal override async Task<Func<Task>> CompeteAsync()
    {
        DocumentConnection connection = await Database.Client.ConnectAsync();
        await connection.ExecuteAsync("BEGIN TRANSACTION");
        await connection.ExecuteAsync("UPDATE people AS p SET p.name = 'Rival' WHERE META(p).id = '1'");
        return async () =>
        {
            await connection.ExecuteAsync("COMMIT");
            await connection.DisposeAsync();
        };
    }

    internal override void Break() => Database.Break();

    internal override Task StopAsync() => Database.StopAsync();
}
