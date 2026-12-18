using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks key-space metadata, statistics and registered function overloads through the IDE tree.
/// </summary>
public sealed class KeyValueCatalogTests
{
    /// <summary>
    /// Each overload has a distinct identity and retains its registration order and null policy.
    /// </summary>
    /// <returns>The catalog and browser check over TCP.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Key-Value: Should list key spaces and registered overloads in order")]
    public async Task GetChildren_KeyValueDatabase_ShouldShowKeySpacesThenSystemFunctionsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = KeyValueDatabaseEngine.CreateBuilder("ide-key-catalog");
        builder.Options.RootPath = program.RootPath;
        builder.Functions.Add(KeyValueFunction.Create<string?, int?, long?>("Describe", (_, count) => count,
            KeyValueNullBehavior.CalledOnNullInput));
        builder.Functions.Add(KeyValueFunction.Create<int, string?, string?>("Describe", (_, text) => text));
        builder.Functions.Add(KeyValueFunction.Create<bool>("Available", () => true));
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("KeyValue", await program.StartAsync(engine, token), token);
        engine.Servers.Single().Sessions.ShouldBeEmpty();

        // Act
        var children = await ide.ChildrenAsync(database, token);
        var system = children.Last();
        var catalog = await ide.ChildrenAsync(system, token);
        var folder = catalog[0];
        var functions = await ide.ChildrenAsync(folder, token);
        var browser = await ide.OpenAsync(database, "Browse keys", token);

        // Assert
        database.HasChildren.ShouldBeTrue();
        database.Actions.ShouldHaveSingleItem().Id.Value.ShouldBe("database.key.browse");
        browser.Views.OfType<TableView>().ShouldHaveSingleItem().Rows.ShouldBeEmpty();
        engine.Servers.Single().Sessions.ShouldHaveSingleItem();
        children.Select(node => node.Label).ShouldBe(["key", "System"]);
        var space = children[0];
        space.HasChildren.ShouldBeFalse();
        space.Actions.ShouldBeEmpty();
        space.Description.ShouldBe("BTree, unique");
        // The entry space format version follows the engine's storage format, so only its shape is checked here.
        var properties = space.Properties.ShouldNotBeNull();
        properties.Select(property => property.Name).ShouldBe(
            ["Database", "Key space ID", "Entry space format version", "Primary index", "Index kind", "Unique"]);
        properties.Where(property => property.Name != "Entry space format version").ShouldBe([new ToolProperty("Database", "smoke"),
            new("Key space ID", "1"), new("Primary index", "key"), new("Index kind", "BTree"), new("Unique", "Yes")]);
        int.Parse(properties[2].Value, CultureInfo.InvariantCulture).ShouldBeGreaterThan(0);
        (await ide.ChildrenAsync(space, token)).ShouldBeEmpty();
        system.HasChildren.ShouldBeTrue();
        catalog.Select(node => node.Label).ShouldBe(["Functions", "Statistics"]);
        folder.HasChildren.ShouldBeTrue();
        functions.Select(node => node.Label).ShouldBe(
            ["Describe(text, integer) → bigint", "Describe(integer, text) → text", "Available() → boolean"]);
        functions.Select(node => node.Id).Distinct().Count().ShouldBe(functions.Count);
        functions.ShouldAllBe(node => !node.HasChildren && node.Actions.Count == 0 && node.Icon == "function");
        functions[0].Properties.ShouldBe([new ToolProperty("Function name", "Describe"), new("Parameters", "TEXT, INTEGER"),
            new("Returns", "BIGINT"), new("Called on null input", "Yes")]);
        functions[1].Properties.ShouldBe([new ToolProperty("Function name", "Describe"), new("Parameters", "INTEGER, TEXT"),
            new("Returns", "TEXT"), new("Called on null input", "No")]);
        functions[2].Properties.ShouldNotBeNull().ShouldContain(new ToolProperty("Parameters", ""));
        (await ide.ChildrenAsync(functions[0], token)).ShouldBeEmpty();
    }

    /// <summary>
    /// The database counter excludes deleted keys and changes only on refresh in the tree.
    /// </summary>
    /// <returns>The live entry, byte count and cache checks.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Key-Value: Should summarize live keys and values until refresh")]
    public async Task GetChildren_KeyValueStatistics_ShouldCountLiveBytesAndCacheUntilRefreshAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = KeyValueDatabaseEngine.CreateBuilder("ide-key-statistics");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        var store = await engine.OpenDatabaseAsync("smoke", token);
        await using var writer = await store.CreateSessionAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("KeyValue", await program.StartAsync(engine, token), token);
        var system = (await ide.ChildrenAsync(database, token)).Last();

        // Act
        var value = new byte[52];
        await using (var transaction = await writer.BeginTransactionAsync(token))
        {
            for (int i = 0; i <= 1000; i++)
            {
                await store.PutAsync(writer, BitConverter.GetBytes(i), value, cancellationToken: token);
            }
            await transaction.CommitAsync(token);
        }
        (await store.TryDeleteAsync(writer, BitConverter.GetBytes(1000), cancellationToken: token)).ShouldBeTrue();
        var leaf = (await ide.ChildrenAsync(system, token)).Last();
        await store.PutAsync(writer, "k"u8.ToArray(), "new"u8.ToArray(), cancellationToken: token);
        var cached = (await ide.ChildrenAsync(system, token)).Last();
        var refreshed = (await ide.ChildrenAsync(database, token)).Last();
        var updated = (await ide.ChildrenAsync(refreshed, token)).Last();

        // Assert
        leaf.Label.ShouldBe("Statistics");
        leaf.HasChildren.ShouldBeFalse();
        leaf.Actions.ShouldBeEmpty();
        (await ide.ChildrenAsync(leaf, token)).ShouldBeEmpty();
        leaf.Description.ShouldBe("1,000 entries · 54.7 KB");
        leaf.Properties.ShouldBe([new ToolProperty("Entries", "1,000"), new("Key and value bytes", "56,000"),
            new("Approximate size", "54.7 KB")]);
        cached.Properties.ShouldBe(leaf.Properties);
        updated.Id.ShouldBe(leaf.Id);
        updated.Properties.ShouldBe([new ToolProperty("Entries", "1,001"), new("Key and value bytes", "56,004"),
            new("Approximate size", "54.7 KB")]);
    }

    /// <summary>
    /// A server stop distinguishes a cached empty catalog from an unrequested or invalidated listing.
    /// </summary>
    /// <param name="expandBeforeStop">Whether to load the function list before stopping the server.</param>
    /// <returns>The lazy loading, cache and error checks.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Key-Value: Should load Functions only on expansion and clear it on refresh")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetChildren_ServerStops_ShouldKeepOnlyPreviouslyLoadedFunctionsUntilRefreshAsync(bool expandBeforeStop)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = KeyValueDatabaseEngine.CreateBuilder("ide-key-offline");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("KeyValue", await program.StartAsync(engine, token), token);
        var system = (await ide.ChildrenAsync(database, token)).Last();
        var folder = (await ide.ChildrenAsync(system, token))[0];
        if (expandBeforeStop)
        {
            (await ide.ChildrenAsync(folder, token)).ShouldBeEmpty();
        }

        // Act
        await engine.Servers.Single().StopAsync(token);
        var functions = await ide.ChildrenAsync(folder, token);
        var refreshed = await ide.ChildrenAsync(database, token);
        var reopened = await ide.ChildrenAsync(refreshed.Last(), token);
        var afterRefresh = await ide.ChildrenAsync(reopened[0], token);

        // Assert
        functions.Select(node => node.Label).ShouldBe(expandBeforeStop ? [] : ["Catalog unavailable"]);
        refreshed.Select(node => node.Label).ShouldBe(["Catalog unavailable", "System"]);
        refreshed[0].Description.ShouldNotBeNullOrWhiteSpace();
        reopened.Select(node => node.Label).ShouldBe(["Functions", "Catalog unavailable"]);
        reopened[0].Id.ShouldBe(folder.Id);
        reopened[1].Description.ShouldNotBeNullOrWhiteSpace();
        afterRefresh.ShouldHaveSingleItem().Label.ShouldBe("Catalog unavailable");
    }
}
