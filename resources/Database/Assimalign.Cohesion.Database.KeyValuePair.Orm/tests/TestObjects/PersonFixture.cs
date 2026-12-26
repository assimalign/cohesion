using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public sealed class PersonFixture : PersonData
{
    internal KeyValueTestDatabase Database { get; private set; } = null!;

    internal override List<string> Statements => Database.Commands;

    internal override Action<string>? Sending { get => Database.Sending; set => Database.Sending = value; }

    public override async Task InitializeAsync()
    {
        Database = await KeyValueTestDatabase.CreateAsync(PersonContext.Entries);
        await Database.StoreAsync(DraftContext.Entries);
        Database.Commands.Clear();
    }

    public override async Task DisposeAsync() => await Database.DisposeAsync();

    internal override PersonContext CreatePeople() => new(Database.Client);

    internal override SampleContext CreateSamples() => new(Database.Client);

    internal override DraftContext CreateDrafts() => new(Database.Client);

    internal override void Break() => Database.Break();

    internal override Task StopAsync() => Database.StopAsync();
}
