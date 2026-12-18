using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Ide.Database.Internal;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks Blob container discovery and its interaction with names opened in the IDE.
/// </summary>
public sealed class BlobContainerTests
{
    /// <summary>
    /// Reopening the branch reflects catalog changes and preserves names opened explicitly.
    /// </summary>
    /// <returns>The TCP catalog and refresh check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Blob containers: Should list ownership and merge opened names after each expansion")]
    public async Task GetBranch_BlobDatabase_ShouldRefreshCatalogAndMergeOpenedNamesAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("ide-blob-catalog");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke", database => database.AddContainer("Z/declared"))
            .AddServer(program.Configure).BuildAsync(token);
        var store = await engine.OpenDatabaseAsync("smoke", token);
        // Container creation and drop are engine-session operations. The IDE reads over TCP.
        await using var writer = await store.CreateSessionAsync(token);
        await writer.CreateContainerAsync("a-files", token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Blob", await program.StartAsync(engine, token), token);

        // Act
        var initial = (await ide.BranchAsync(database, token)).Children;
        var form = await ide.OpenAsync(database, "Open a container by name", token);
        var open = form.Views.OfType<FormView>().ShouldHaveSingleItem().CommandId;
        var missing = await ide.InvokeAsync(database, open, new JsonObject { ["name"] = "0/missing" }, form.Id, token);
        var duplicate = await ide.InvokeAsync(database, open, new JsonObject { ["name"] = "a-files" }, form.Id, token);
        var merged = (await ide.BranchAsync(database, token)).Children;

        await writer.CreateContainerAsync("b-new", token);
        var afterCreate = (await ide.BranchAsync(database, token)).Children;
        var added = afterCreate.Single(node => node.Label == "b-new");
        await writer.DropContainerAsync("b-new", token);
        await writer.DropContainerAsync("a-files", token);
        var afterDrop = (await ide.BranchAsync(database, token)).Children;
        var stale = await Should.ThrowAsync<ToolException>(() =>
            ide.Tool.OpenPanelAsync(added.Id, "database.blob.browse", token).AsTask());
        var missingBrowser = await ide.OpenAsync(afterDrop[1], "Browse blobs", token);

        // Assert
        database.ReloadOnExpand.ShouldBeTrue();
        initial.Select(node => node.Label).ShouldBe(["Z/declared", "a-files", "System"]);
        initial[0].Id.Value.ShouldBe($"{database.Id}/containers/Z%2Fdeclared");
        initial[0].Properties.ShouldBe([new ToolProperty("Owner", "Schema"), new("Owning schema", "smoke")]);
        initial[1].Properties.ShouldBe([new ToolProperty("Owner", "Adhoc"), new("Owning schema", "None")]);
        foreach (var container in initial.SkipLast(1))
        {
            container.Icon.ShouldBe("container");
            container.Context.ShouldBe("container");
            container.HasChildren.ShouldBeFalse();
            container.Description.ShouldBeNull();
            container.Actions.ShouldBe([
                new ToolAction("database.blob.browse", "Browse blobs", "blob", true),
                new ToolAction("database.blob.uploadFiles", "Upload files...", "upload", InvokesCommand: true, AcceptsFiles: true)]);
        }

        missing.ChangedNodes.ShouldBe([database.Id]);
        duplicate.ChangedNodes.ShouldBe([database.Id]);
        merged.Select(node => node.Label).ShouldBe(["Z/declared", "a-files", "0/missing", "System"]);
        merged[1].Id.ShouldBe(initial[1].Id);
        merged[1].Properties.ShouldBe(initial[1].Properties);
        merged[2].Id.Value.ShouldBe($"{database.Id}/containers/0%2Fmissing");
        merged[2].Description.ShouldBe("Opened by name");
        merged[2].Properties.ShouldBeNull();
        merged[2].Actions.ShouldBe(initial[0].Actions);
        afterCreate.Select(node => node.Label).ShouldBe(["Z/declared", "a-files", "b-new", "0/missing", "System"]);
        added.Properties.ShouldBe(initial[1].Properties);
        afterDrop.Select(node => node.Id).ShouldBe([initial[0].Id, merged[2].Id, initial[1].Id, initial[2].Id]);
        afterDrop[2].Description.ShouldBe("Opened by name");
        afterDrop[2].Properties.ShouldBeNull();
        stale.Code.ShouldBe(ToolErrorCode.UnknownNode);
        missingBrowser.Views.OfType<MessagesView>().ShouldHaveSingleItem().Items.ShouldHaveSingleItem()
            .Severity.ShouldBe(ToolMessageSeverity.Error);
    }

    /// <summary>
    /// A lost server connection shows the catalog error and keeps explicitly opened names.
    /// </summary>
    /// <returns>The catalog failure check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Blob containers: Should keep opened names when the catalog is unavailable")]
    public async Task GetBranch_BlobServerStops_ShouldKeepOpenedNamesAfterErrorAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("ide-blob-offline");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke", database => database.AddContainer("declared"))
            .AddServer(program.Configure).BuildAsync(token);
        await using var ide = new DatabaseIde(token);
        var database = await ide.ConnectAsync("Blob", await program.StartAsync(engine, token), token);
        var listed = (await ide.BranchAsync(database, token)).Children.Single(node => node.Context == "container");
        await ide.InvokeAsync(database, "database.container.open", new JsonObject { ["name"] = "opened" }, cancellationToken: token);

        // Act
        await engine.Servers.Single().StopAsync(token);
        var children = (await ide.BranchAsync(database, token)).Children;
        var stale = await Should.ThrowAsync<ToolException>(() =>
            ide.Tool.OpenPanelAsync(listed.Id, "database.blob.browse", token).AsTask());

        // Assert
        children.Select(node => node.Label).ShouldBe(["Catalog unavailable", "opened", "System"]);
        children[0].Id.Value.ShouldBe($"{database.Id}/error");
        children[0].Description.ShouldNotBeNullOrWhiteSpace();
        children[1].Description.ShouldBe("Opened by name");
        children[1].Properties.ShouldBeNull();
        stale.Code.ShouldBe(ToolErrorCode.UnknownNode);
        (await ide.ChildrenAsync(children.Last(), token)).ShouldHaveSingleItem().Label.ShouldBe("Container statistics");
    }

    /// <summary>
    /// Closing the connection before the first enumeration step exercises the listing guard deterministically.
    /// </summary>
    /// <returns>The deferred listing failure check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Blob containers: Should recognize a listing guard failure only for a closed connection")]
    public async Task IsFailure_ConnectionClosesBeforeEnumeration_ShouldRecognizeClosedBlobConnectionAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("ide-blob-deferred");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        await using var session = new WireSession(WireSession.ParseLocalEndPoint($"cohesion-db://{endpoint}").ShouldNotBeNull(),
            DatabaseModel.Blob, "smoke");
        var connection = await session.ConnectAsync<BlobConnection>(token);
        await using var listing = connection.GetContainersAsync(token).GetAsyncEnumerator();

        // Act
        await connection.DisposeAsync();
        var error = await Should.ThrowAsync<ObjectDisposedException>(() => listing.MoveNextAsync().AsTask());

        // Assert
        session.IsFailure(error).ShouldBeTrue();
        (await session.ConnectAsync<BlobConnection>(token)).IsOpen.ShouldBeTrue();
        session.IsFailure(error).ShouldBeFalse();
    }
}
