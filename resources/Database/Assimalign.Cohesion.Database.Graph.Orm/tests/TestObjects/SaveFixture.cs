using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public sealed class SaveFixture : SaveData
{
    internal GraphTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Statements;

    internal override Action<string>? Sending { get => Database.Sending; set => Database.Sending = value; }

    public override async Task InitializeAsync()
        => Database = await GraphTestDatabase.CreateAsync([.. ShopContext.Statements, .. CrewContext.Statements, .. PersonContext.Statements, .. DraftContext.Statements,
            "CREATE INDEX FOR (n:Sample) ON (n.id)"]);

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override ShopContext CreateShop() => new(Database.Client);

    internal override CrewContext CreateCrews() => new(Database.Client);

    internal override PersonContext CreatePeople() => new(Database.Client);

    internal override SampleContext CreateSamples() => new(Database.Client);

    internal override DraftContext CreateDrafts() => new(Database.Client);

    internal override Task<Func<Task>> CompeteAsync() => CompeteAsync("MATCH (n:Person {id: 1}) SET n.name = 'Rival'");

    /// <summary>
    /// Changes something in a transaction that stays open, so that a save has to wait for it.
    /// </summary>
    /// <param name="statement">The statement for the change.</param>
    /// <returns>A function that ends the wait.</returns>
    internal async Task<Func<Task>> CompeteAsync(string statement)
    {
        GraphConnection connection = await Database.Client.ConnectAsync();
        // A save starts with BEGIN, so this is not one.
        await connection.ExecuteAsync("START TRANSACTION");
        await connection.ExecuteAsync(statement);
        return async () =>
        {
            await connection.ExecuteAsync("COMMIT");
            await connection.DisposeAsync();
        };
    }

    internal override void Break() => Database.Break();

    internal override Task StopAsync() => Database.StopAsync();
}
