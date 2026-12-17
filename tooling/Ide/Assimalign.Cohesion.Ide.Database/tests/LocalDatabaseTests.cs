using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Ide.Database.Internal;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Exercises local discovery with isolated development folders and real process identities.
/// </summary>
public sealed class LocalDatabaseTests
{
    /// <summary>
    /// A running query target keeps its session across updates and expires with its program.
    /// </summary>
    /// <returns>The polling and query check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Watch: Should discover a live program, retain its SQL session and retire it on removal")]
    public async Task WatchChanges_LiveProgram_ShouldKeepQueryTargetUntilRemovalAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = SqlDatabaseEngine.CreateBuilder("orders");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        var resource = new DatabaseEngineEntry("orders", "Sql",
            ["cohesion-db://invalid.example:5740", $"cohesion-db://{endpoint}", "cohesion-db://localhost:1"], ["smoke"]);
        var file = LocalFile(resource);
        string directory = Path.Combine(program.RootPath, "run");
        await using var tool = new DatabaseTool(directory, TimeSpan.FromMilliseconds(50));
        await using var changes = tool.WatchChangesAsync(token).GetAsyncEnumerator();
        var local = (await tool.GetChildrenAsync(null, token))[0];
        (await tool.GetChildrenAsync(local.Id, token)).ShouldBeEmpty();

        // Act
        Directory.CreateDirectory(directory);
        string path = Publish(directory, file);
        (await changes.MoveNextAsync()).ShouldBeTrue();
        changes.Current.ShouldBe(local.Id);
        var application = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();
        var server = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();
        var database = (await tool.GetChildrenAsync(server.Id, token)).ShouldHaveSingleItem();
        var opened = await tool.InvokeAsync(Command(database), cancellationToken: token);
        var query = new QueryRequest("sql", "SELECT 42;", opened.OpenDocument.ShouldNotBeNull().TargetNodeId);
        var first = await tool.ExecuteAsync(query, token);
        var session = engine.Servers.Single().Sessions.Single();
        Publish(directory, file with { Engines = [resource with { Databases = ["smoke", "sibling"] }] });
        (await changes.MoveNextAsync()).ShouldBeTrue();
        changes.Current.ShouldBe(local.Id);
        var updated = await tool.GetChildrenAsync(server.Id, token);
        var second = await tool.ExecuteAsync(query, token);

        // Assert
        application.Label.ShouldBe(file.Application);
        application.Description.ShouldBe($"PID {Environment.ProcessId}");
        server.Label.ShouldBe("orders");
        server.Description.ShouldBe("Sql");
        database.Label.ShouldBe("smoke");
        query.TargetNodeId.ShouldBe(database.Id);
        first.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe("42");
        updated.Select(node => node.Label).ShouldBe(["smoke", "sibling"]);
        updated[0].Id.ShouldBe(database.Id);
        second.Views.OfType<TableView>().Single().Rows.Single().Single().ShouldBe("42");
        engine.Servers.Single().Sessions.Single().ShouldBeSameAs(session);

        File.Delete(path);
        (await changes.MoveNextAsync()).ShouldBeTrue();
        changes.Current.ShouldBe(local.Id);
        (await tool.GetChildrenAsync(local.Id, token)).ShouldBeEmpty();
        var failure = await Should.ThrowAsync<ToolException>(() => tool.ExecuteAsync(query, token).AsTask());
        failure.Code.ShouldBe(ToolErrorCode.UnknownNode);
    }

    /// <summary>
    /// Identical inventories published by one process must have independent query targets.
    /// </summary>
    /// <returns>The file identity check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should distinguish two programs hosted in one process across refreshes")]
    public async Task GetChildren_SharedProcess_ShouldKeepDistinctProgramAndDatabaseIdsAsync()
    {
        // Arrange
        using var program = new DatabaseProgram();
        var token = CancellationToken.None;
        var file = LocalFile(new DatabaseEngineEntry("orders", "Sql", ["cohesion-db://localhost:5740"], ["smoke"]));
        string first = Publish(program.RootPath, file);
        string second = Publish(program.RootPath, file, sequence: 1);
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMinutes(1));
        var local = (await tool.GetChildrenAsync(null, token))[0];

        // Act
        var programs = await tool.GetChildrenAsync(local.Id, token);
        await tool.InvokeAsync(Command(local), cancellationToken: token);
        var refreshed = await tool.GetChildrenAsync(local.Id, token);

        // Assert
        programs.Count.ShouldBe(2);
        refreshed.Select(node => node.Id).ShouldBe(programs.Select(node => node.Id));
        Path.GetFileName(Path.GetDirectoryName(first)).ShouldEndWith(".database", Case.Sensitive);
        Path.GetFileName(Path.GetDirectoryName(second)).ShouldEndWith(".database.1", Case.Sensitive);
        foreach (string suffix in new[] { "", ".1" })
        {
            string stem = Uri.EscapeDataString($"{file.ProcessId}-Local_program{suffix}");
            string id = FormattableString.Invariant($"local:{stem}:{file.ProcessStartTime.Ticks}");
            var application = refreshed.Single(node => node.Id.Value == id);
            var engine = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();
            var database = (await tool.GetChildrenAsync(engine.Id, token)).ShouldHaveSingleItem();
            database.Id.Value.ShouldBe($"{id}:orders:smoke");
        }
    }

    /// <summary>
    /// A throwing change callback must leave the timer running and allow a clean shutdown.
    /// </summary>
    /// <returns>The polling recovery check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Poll: Should discover another program and dispose after a failed scan")]
    public async Task Poll_ThrowingChangeCallback_ShouldContinueDiscoveryAndDisposeAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var file = LocalFile(new DatabaseEngineEntry("orders", "Sql", ["cohesion-db://localhost:5740"], ["smoke"]));
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var tree = new LocalDatabaseTree(program.RootPath, TimeSpan.FromMilliseconds(20),
            [new("sql", "SQL", "Sql")], _ =>
            {
                if (failed.TrySetResult())
                {
                    throw new InvalidOperationException();
                }
                recovered.TrySetResult();
            });
        await tree.ScanAsync(startPolling: true, token);

        // Act
        Publish(program.RootPath, file);
        await failed.Task.WaitAsync(token);
        Publish(program.RootPath, file with { Application = "New program" });
        await recovered.Task.WaitAsync(token);

        // Assert
        tree.Children(LocalDatabaseTree.Root.Id).ShouldNotBeNull().ShouldContain(node => node.Label == "New program");
    }

    /// <summary>
    /// Listing a discovered Graph database leaves the server idle until expansion.
    /// </summary>
    /// <returns>The local Graph discovery check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should list a local graph before opening a server session")]
    public async Task GetChildren_LocalGraphDatabase_ShouldConnectOnlyOnExpansionAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = GraphDatabaseEngine.CreateBuilder("local-graph");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        await using (var session = await (await engine.OpenDatabaseAsync("smoke", token)).CreateSessionAsync(token))
        {
            await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {} OPEN;", cancellationToken: token);
        }

        Publish(program.RootPath, LocalFile(new DatabaseEngineEntry("local-graph", "Graph",
            [$"cohesion-db://{endpoint}"], ["smoke"])));
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMinutes(1));
        var local = (await tool.GetChildrenAsync(null, token))[0];
        var application = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();
        var server = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();

        // Act
        var database = (await tool.GetChildrenAsync(server.Id, token)).ShouldHaveSingleItem();

        // Assert
        database.Label.ShouldBe("smoke");
        database.HasChildren.ShouldBeTrue();
        database.Properties.ShouldBeNull();
        engine.Servers.Single().Sessions.ShouldBeEmpty();
        var children = await tool.GetChildrenAsync(database.Id, token);
        var graphType = children[0];
        graphType.Label.ShouldBe("Graph type");
        graphType.Properties.ShouldNotBeNull().ShouldContain(new ToolProperty("Mode", "OPEN"));
        var system = children.Last();
        system.Label.ShouldBe("System");
        (await tool.GetChildrenAsync(system.Id, token)).ShouldContain(node => node.Label == "Object ownership");
        engine.Servers.Single().Sessions.ShouldHaveSingleItem();
    }

    /// <summary>
    /// Local KeyValuePair discovery gives the database its key spaces and System catalog.
    /// </summary>
    /// <returns>The local Key-Value tree check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should browse a local Key-Value database and its functions")]
    public async Task GetChildren_LocalKeyValueDatabase_ShouldShowKeySpacesAndFunctionsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = KeyValueDatabaseEngine.CreateBuilder("local-keys");
        builder.Options.RootPath = program.RootPath;
        builder.Functions.Add(KeyValueFunction.Create<string, int>("Length", text => text.Length));
        await using var engine = await builder.AddDatabase("smoke").AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        Publish(program.RootPath, LocalFile(new DatabaseEngineEntry("local-keys", "KeyValuePair",
            [$"cohesion-db://{endpoint}"], ["smoke"])));
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMinutes(1));
        var local = (await tool.GetChildrenAsync(null, token))[0];
        var application = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();
        var server = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();
        var database = (await tool.GetChildrenAsync(server.Id, token)).ShouldHaveSingleItem();
        engine.Servers.Single().Sessions.ShouldBeEmpty();

        // Act
        var children = await tool.GetChildrenAsync(database.Id, token);
        var catalog = await tool.GetChildrenAsync(children.Last().Id, token);
        var functions = await tool.GetChildrenAsync(catalog[0].Id, token);

        // Assert
        database.HasChildren.ShouldBeTrue();
        database.Actions.ShouldHaveSingleItem().Title.ShouldBe("Browse keys");
        children.Select(node => node.Label).ShouldBe(["key", "System"]);
        children[0].Properties.ShouldNotBeNull().ShouldContain(new ToolProperty("Database", "smoke"));
        catalog.Select(node => node.Label).ShouldBe(["Functions", "Statistics"]);
        catalog[1].Description.ShouldBe("0 entries · 0 B");
        functions.ShouldHaveSingleItem().Label.ShouldBe("Length(text) → integer");
        engine.Servers.Single().Sessions.ShouldHaveSingleItem();
    }

    /// <summary>
    /// A discovered Blob database lists and browses containers through its workspace.
    /// </summary>
    /// <returns>The local Blob discovery check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should list containers under a local Blob database")]
    public async Task GetBranch_LocalBlobDatabase_ShouldListAndBrowseContainersAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var builder = BlobDatabaseEngine.CreateBuilder("local-blob");
        builder.Options.RootPath = program.RootPath;
        await using var engine = await builder.AddDatabase("smoke", database => database.AddContainer("files"))
            .AddServer(program.Configure).BuildAsync(token);
        string endpoint = await program.StartAsync(engine, token);
        Publish(program.RootPath, LocalFile(new DatabaseEngineEntry("local-blob", "Blob",
            [$"cohesion-db://{endpoint}"], ["smoke"])));
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMinutes(1));
        var local = (await tool.GetChildrenAsync(null, token))[0];
        var application = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();
        var server = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();
        var database = (await tool.GetChildrenAsync(server.Id, token)).ShouldHaveSingleItem();
        engine.Servers.Single().Sessions.ShouldBeEmpty();

        // Act
        var children = (await tool.GetBranchAsync(database.Id, token)).Children;
        var container = children[0];
        var browser = await tool.OpenPanelAsync(container.Id, "database.blob.browse", token);

        // Assert
        database.ReloadOnExpand.ShouldBeTrue();
        children.Select(node => node.Label).ShouldBe(["files", "System"]);
        container.Id.Value.ShouldBe($"{database.Id}/containers/files");
        container.Label.ShouldBe("files");
        container.Properties.ShouldBe([new ToolProperty("Owner", "Schema"), new("Owning schema", "smoke")]);
        browser.Views.OfType<TableView>().ShouldHaveSingleItem().Rows.ShouldBeEmpty();
        engine.Servers.Single().Sessions.ShouldHaveSingleItem();
    }

    /// <summary>
    /// A stale or incomplete development folder must not appear in the tree.
    /// </summary>
    /// <returns>The stale and malformed file check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should ignore stale, unlisted, unreadable and future files")]
    public async Task GetChildren_InvalidAndStaleFiles_ShouldSkipWithoutDeletingAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var file = LocalFile(new DatabaseEngineEntry("orders", "Sql", ["cohesion-db://localhost:5740"], ["smoke"]));
        using var child = Process.Start(OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/d /c exit 0")
            : new ProcessStartInfo("/bin/sh", "-c \"exit 0\"")).ShouldNotBeNull();
        await child.WaitForExitAsync(token);
        string dead = Publish(program.RootPath, file with { ProcessId = child.Id });
        string mismatch = Publish(program.RootPath, file with { ProcessStartTime = file.ProcessStartTime.AddMinutes(-1) });
        string malformed = Publish(program.RootPath, file, sequence: 1);
        string future = Publish(program.RootPath, file, sequence: 2);
        string large = Publish(program.RootPath, file, sequence: 3);
        string unlisted = Publish(program.RootPath, file, sequence: 4, listed: false);
        File.WriteAllText(malformed, "{");
        string json = File.ReadAllText(future);
        File.WriteAllText(future, json.Replace("\"schema\":1", "\"schema\":2", StringComparison.Ordinal));
        File.WriteAllText(large, json.PadRight(1024 * 1024 + 1));
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMilliseconds(50));

        // Act
        var local = (await tool.GetChildrenAsync(null, token))[0];
        var applications = await tool.GetChildrenAsync(local.Id, token);

        // Assert
        applications.ShouldBeEmpty();
        File.Exists(dead).ShouldBeTrue();
        File.Exists(mismatch).ShouldBeTrue();
        File.Exists(unlisted).ShouldBeTrue();
        File.Exists(malformed).ShouldBeTrue();
        File.Exists(future).ShouldBeTrue();
        File.Exists(large).ShouldBeTrue();
    }

    /// <summary>
    /// Unix discovery must ignore development files that other users can change.
    /// </summary>
    /// <param name="access">A write permission outside the owner.</param>
    /// <param name="manifest">Whether to grant write access to the manifest.</param>
    /// <returns>The file mode check.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should ignore files writable by the group or others on Unix")]
    [InlineData(UnixFileMode.GroupWrite, false)]
    [InlineData(UnixFileMode.OtherWrite, false)]
    [InlineData(UnixFileMode.GroupWrite, true)]
    [InlineData(UnixFileMode.OtherWrite, true)]
    public async Task GetChildren_WritableByOthers_ShouldSkipFileAsync(UnixFileMode access, bool manifest)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var program = new DatabaseProgram();
        var file = LocalFile(new DatabaseEngineEntry("orders", "Sql", ["cohesion-db://127.0.0.1:5740"], ["smoke"]));
        string path = Publish(program.RootPath, file);
        if (manifest) { path = Path.Combine(Path.GetDirectoryName(path)!, DevelopmentManifest.FileName); }
        File.SetUnixFileMode(path, File.GetUnixFileMode(path) | access);
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMilliseconds(50));

        // Act
        var local = (await tool.GetChildrenAsync(null, CancellationToken.None))[0];
        var applications = await tool.GetChildrenAsync(local.Id, CancellationToken.None);

        // Assert
        applications.ShouldBeEmpty();
        File.Exists(path).ShouldBeTrue();
    }

    /// <summary>
    /// Cleanup must leave the target of a redirected run directory untouched.
    /// </summary>
    /// <returns>The symbolic link check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should not sweep a symbolic link to another directory")]
    public async Task GetChildren_LinkedDirectory_ShouldNotReadOrDeleteFilesAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        using var program = new DatabaseProgram();
        string directory = Directory.CreateDirectory(Path.Combine(program.RootPath, "target")).FullName;
        var link = Directory.CreateSymbolicLink(Path.Combine(program.RootPath, "run"), directory);
        var file = LocalFile(new DatabaseEngineEntry("orders", "Sql", ["cohesion-db://localhost:5740"], ["smoke"]));
        Publish(directory, file);
        string stale = Publish(directory, file with { Application = "stale", ProcessStartTime = file.ProcessStartTime.AddMinutes(-1) });
        await using var tool = new DatabaseTool(link.FullName, TimeSpan.FromMilliseconds(50));

        // Act
        var local = (await tool.GetChildrenAsync(null, CancellationToken.None))[0];
        var applications = await tool.GetChildrenAsync(local.Id, CancellationToken.None);

        // Assert
        applications.ShouldBeEmpty();
        File.Exists(stale).ShouldBeTrue();
    }

    /// <summary>
    /// Initial discovery and rescans of the same file leave the change stream empty.
    /// </summary>
    /// <returns>The scanner lifetime check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Dispose: Should complete the stream without changes for an unchanged program")]
    public async Task Dispose_UnchangedProgram_ShouldCompleteWithoutChangesAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var program = new DatabaseProgram();
        var file = LocalFile(new DatabaseEngineEntry("orders", "Sql", ["cohesion-db://localhost:5740"], ["smoke"]));
        Publish(program.RootPath, file);
        var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMilliseconds(10));
        await using var changes = tool.WatchChangesAsync(token).GetAsyncEnumerator();

        // Act
        await using (tool)
        {
            (await tool.GetChildrenAsync("local", token)).ShouldBeEmpty();
            var local = (await tool.GetChildrenAsync(null, token))[0];
            (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem().Label.ShouldBe(file.Application);
            await tool.GetChildrenAsync(null, token);
            await tool.InvokeAsync(Command(local), cancellationToken: token);
        }

        // Assert
        (await changes.MoveNextAsync()).ShouldBeFalse();
    }

    /// <summary>
    /// The advertised model controls the workspace actions. An untrusted endpoint cannot redirect to a DNS name.
    /// </summary>
    /// <returns>The local resource tree check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Scan: Should map engine models, explain empty nodes and skip invalid endpoints")]
    public async Task GetChildren_EngineModels_ShouldExposeWorkspaceActionsAndSkipInvalidEndpointsAsync()
    {
        // Arrange
        using var program = new DatabaseProgram();
        const string endpoint = "cohesion-db://[::1]:5740";
        string other = Publish(program.RootPath, LocalFile() with { Application = "Other program" });
        var file = LocalFile(
            new DatabaseEngineEntry("docs", "Document", [endpoint], ["a"]),
            new DatabaseEngineEntry("graph", "Graph", [endpoint], ["b"]),
            new DatabaseEngineEntry("keys", "KeyValuePair", [endpoint], ["c"]),
            new DatabaseEngineEntry("blobs", "Blob", [endpoint], ["d"]),
            new DatabaseEngineEntry("custom", "Custom", [endpoint], ["e"]),
            new DatabaseEngineEntry("empty", "Sql", ["cohesion-db://localhost:5740"], []),
            new DatabaseEngineEntry("metrics", "TimeSeries", [endpoint], ["samples"]),
            new DatabaseEngineEntry("invalid", "Sql",
                ["cohesion-db://example.org:5740", "cohesion-db://localhost", "cohesion-db://127.0.0.1:0",
                 "cohesion-db://user@localhost:5740", "https://localhost:5740", "localhost:5740",
                 "cohesion-db://localhost:5740/path", "cohesion-db://localhost:5740?query"], ["x"]));
        Publish(program.RootPath, file);
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMilliseconds(50));
        var token = CancellationToken.None;
        var local = (await tool.GetChildrenAsync(null, token))[0];
        var application = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();

        // Act
        var engines = await tool.GetChildrenAsync(application.Id, token);
        ToolNode[] nodes = await Task.WhenAll(engines.Select(async engine =>
            (await tool.GetChildrenAsync(engine.Id, token)).ShouldHaveSingleItem()));

        // Assert
        File.Exists(other).ShouldBeTrue();
        application.Label.ShouldBe(file.Application);
        engines.Select(node => node.Label).ShouldBe(["docs", "graph", "keys", "blobs", "custom", "empty", "metrics"]);
        nodes.Take(4).Select(node => node.Actions.Single().Title).ShouldBe(
            ["New OQL query", "New GQL query", "Browse keys", "Open a container by name"]);
        engines[4].Icon.ShouldBe("connection");
        nodes[4].Label.ShouldBe("Custom engine (not supported)");
        nodes[5].Label.ShouldBe("No open databases");
        engines[6].Icon.ShouldBe("connection");
        nodes[6].Label.ShouldBe("TimeSeries engine (not supported)");
        nodes.Skip(4).ShouldAllBe(node => !node.HasChildren && node.Actions.Count == 0);
    }

    /// <summary>
    /// Local engines and saved connections use the same icon for each supported model.
    /// </summary>
    /// <param name="engineModel">The model advertised by the local engine.</param>
    /// <param name="connectionModel">The model specified in the saved connection.</param>
    /// <param name="icon">The semantic icon expected on both nodes.</param>
    /// <returns>The tree icon check.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Tree: Should use model icons for engines and saved connections")]
    [InlineData("Sql", "Sql", "model.sql")]
    [InlineData("Document", "Documents", "model.documents")]
    [InlineData("Graph", "Graph", "model.graph")]
    [InlineData("KeyValuePair", "KeyValue", "model.keyvalue")]
    [InlineData("Blob", "Blob", "model.blob")]
    public async Task GetChildren_SupportedModel_ShouldUseModelIconAsync(string engineModel, string connectionModel, string icon)
    {
        // Arrange
        using var program = new DatabaseProgram();
        var resource = new DatabaseEngineEntry("engine", engineModel, ["cohesion-db://localhost:5740"], ["sample"]);
        Publish(program.RootPath, LocalFile(resource));
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMinutes(1));
        tool.Configure(JsonElement.Parse($$"""
            {"connections":[{"name":"Saved","endpoint":"localhost:5740","model":"{{connectionModel}}","database":"sample"}]}
            """));
        var token = CancellationToken.None;

        // Act
        var roots = await tool.GetChildrenAsync(null, token);
        var application = (await tool.GetChildrenAsync(roots[0].Id, token)).ShouldHaveSingleItem();
        var engine = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();
        var connection = (await tool.GetChildrenAsync(roots[1].Id, token)).ShouldHaveSingleItem();

        // Assert
        engine.Icon.ShouldBe(icon);
        connection.Icon.ShouldBe(icon);
    }

    /// <summary>
    /// Manual targets and successive runs occupy distinct id spaces even when labels repeat.
    /// </summary>
    /// <returns>The refresh and identity check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Refresh: Should rescan immediately and keep manual targets separate")]
    public async Task Invoke_Refresh_ShouldDistinguishRunsAndManualConnectionsAsync()
    {
        // Arrange
        using var program = new DatabaseProgram();
        var token = CancellationToken.None;
        var file = LocalFile(new DatabaseEngineEntry("a:b", "Sql", ["cohesion-db://localhost:5740"], ["c/d"]));
        await using var tool = new DatabaseTool(program.RootPath, TimeSpan.FromMinutes(1));
        var roots = await tool.GetChildrenAsync(null, token);
        var local = roots[0];
        local.Id.Value.ShouldBe("local");
        local.Icon.ShouldBe("local");
        local.Context.ShouldBe("local");
        var refresh = local.Actions.ShouldHaveSingleItem();
        refresh.Id.Value.ShouldBe("database.local.refresh");
        refresh.Title.ShouldBe("Refresh");
        refresh.InvokesCommand.ShouldBeTrue();

        // Act
        Publish(program.RootPath, file);
        var result = await tool.InvokeAsync(Command(local), cancellationToken: token);
        var application = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();
        var engine = (await tool.GetChildrenAsync(application.Id, token)).ShouldHaveSingleItem();
        var database = (await tool.GetChildrenAsync(engine.Id, token)).ShouldHaveSingleItem();
        tool.Configure(JsonElement.Parse($$"""
            {"connections":[{"name":"{{database.Id}}","endpoint":"localhost:5740","model":"Sql","database":"manual"}]}
            """));
        var manual = (await tool.GetChildrenAsync(roots[1].Id, token)).ShouldHaveSingleItem();
        var target = (await tool.GetChildrenAsync(manual.Id, token)).ShouldHaveSingleItem();
        Publish(program.RootPath, file with { ProcessStartTime = file.ProcessStartTime.AddSeconds(1) });
        await tool.InvokeAsync(Command(local), cancellationToken: token);
        var replacement = (await tool.GetChildrenAsync(local.Id, token)).ShouldHaveSingleItem();

        // Assert
        result.ChangedNodes.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(local.Id);
        manual.Label.ShouldBe(database.Id.Value);
        manual.Id.ShouldNotBe(database.Id);
        target.Label.ShouldBe("manual");
        replacement.Id.ShouldNotBe(application.Id);
        (await tool.GetChildrenAsync(manual.Id, token)).ShouldHaveSingleItem().Id.ShouldBe(target.Id);
    }

    private static ToolCommand Command(ToolNode node)
        => new("cohesion.database", node.Actions.Single().Id, JsonElement.Parse("{}"), node.Id);

    private sealed record LocalSnapshot(int ProcessId, DateTime ProcessStartTime, string Application, DatabaseEngineEntry[] Engines);

    private static LocalSnapshot LocalFile(params DatabaseEngineEntry[] engines)
    {
        using var current = Process.GetCurrentProcess();
        return new LocalSnapshot(current.Id, current.StartTime.ToUniversalTime(), "Local program", engines);
    }

    private static string Publish(string directory, LocalSnapshot file, long sequence = 0, bool listed = true)
    {
        string folder = Path.Combine(directory, DevelopmentDirectory.GetFolderName(file.ProcessId, file.Application, "database", sequence));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, DatabaseDevelopmentFile.FileName);
        var manifest = new DevelopmentManifest(file.ProcessId, file.ProcessStartTime, file.Application, "database",
            listed ? [DatabaseDevelopmentFile.FileName] : ["other.json"]);
        Write(path, new DatabaseDevelopmentFile(file.Engines).Serialize());
        Write(Path.Combine(folder, DevelopmentManifest.FileName), manifest.Serialize());
        return path;
    }

    private static void Write(string path, byte[] content)
    {
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
