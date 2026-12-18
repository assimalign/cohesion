using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Ide.Web.Internal;
using Assimalign.Cohesion.Ide.Web.Tests.TestObjects;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Ide.Web.Tests;

/// <summary>
/// Launches an actual Local Web program and follows the same tree, command and query calls as an IDE.
/// </summary>
public sealed class WebToolTests
{
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Identity: The earliest instance should keep the plain application id")]
    public void AssignIds_DuplicateApplications_ShouldOrderByStartTimeThenPidWithinEachSequence()
    {
        // Arrange
        var first = new DevelopmentManifest(80, DateTime.UnixEpoch, "Demo/Orders", "web", [WebDevelopmentFile.FileName]);
        var later = first with { ProcessId = 10, ProcessStartTime = first.ProcessStartTime.AddSeconds(1) };
        var tied = later with { ProcessId = 20 };
        var numbered = first with { Application = "Demo/Orders.2" };
        static (string, DevelopmentManifest, WebDevelopmentFile) Entry(DevelopmentManifest manifest, long sequence = 0)
            => (DevelopmentDirectory.GetFolderName(manifest.ProcessId, manifest.Application, "web", sequence),
                manifest, new WebDevelopmentFile([], [], []));

        // Act
        var ids = LocalWebTree.AssignIds([Entry(tied), Entry(later), Entry(first, 2), Entry(numbered), Entry(first)])
            .ToDictionary(pair => pair.Id, pair => pair.Manifest);

        // Assert
        ids.Count.ShouldBe(5);
        ids["web:Demo%2FOrders"].ShouldBe(first);
        ids["web:Demo%2FOrders:instance:2"].ShouldBe(later);
        ids["web:Demo%2FOrders:instance:3"].ShouldBe(tied);
        ids["web:Demo%2FOrders:2"].ShouldBe(first);
        ids["web:Demo%2FOrders.2"].ShouldBe(numbered);
    }

    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Restart: An open request should follow the new listener before the next poll")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RestartedProgram_ShouldKeepTheDocumentBindingAsync(bool completeFirst)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var fixture = new WebFixture();
        await fixture.StartAsync(false, cancellationToken: token);
        await using var tool = new WebTool(fixture.RunDirectory, TimeSpan.FromMinutes(1));
        var app = (await tool.GetChildrenAsync("local", token)).Single();
        var group = (await tool.GetChildrenAsync(app.Id, token)).Single(node => node.Label == "orders");
        var route = (await tool.GetChildrenAsync(group.Id, token)).Single(node => node.Label == "GET /orders");
        var document = (await tool.InvokeAsync(new("cohesion.web", route.Actions.Single().Id, default, route.Id),
            cancellationToken: token)).OpenDocument.ShouldNotBeNull();
        var query = new QueryRequest(document.Language, document.InitialText, document.TargetNodeId);

        // Act
        await fixture.StopAsync(token);
        var stopped = await Should.ThrowAsync<ToolException>(() => tool.ExecuteAsync(query, token).AsTask());
        // Reserve the old port so the OS cannot hand it back to the second process.
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, new Uri(app.Description!).Port));
        await fixture.StartAsync(false, cancellationToken: token);
        if (completeFirst)
        {
            var paths = await tool.CompleteAsync(new("http", "GET ", document.TargetNodeId), 4, token);
            paths.Items.ShouldContain(item => item.Label == "/orders");
        }
        var panel = await tool.ExecuteAsync(query, token);
        var current = (await tool.GetChildrenAsync("local", token)).Single();

        // Assert
        stopped.Code.ShouldBe(ToolErrorCode.UnknownNode);
        current.Id.ShouldBe(document.TargetNodeId);
        current.Description.ShouldNotBe(app.Description);
        var properties = panel.Views.OfType<PropertiesView>().Single().Items;
        properties.Single(item => item.Name == "URL").Value.ShouldBe(current.Description + "/orders");
        properties.Single(item => item.Name == "Status").Value.ShouldBe("200 OK");
        panel.Views.OfType<TextView>().Single().Text.ShouldContain("Coffee");
        (await tool.GetChildrenAsync(current.Id, token)).ShouldContain(node => node.Id == group.Id);
        (await tool.GetChildrenAsync(group.Id, token)).ShouldContain(node => node.Id == route.Id);
    }

    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Expand: Should prefer live operations and fall back to routes")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetChildrenAsync_LocalProgram_ShouldOfferBoundRequestsAsync(bool openApi, bool fail)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var fixture = new WebFixture();
        await fixture.StartAsync(openApi, fail, cancellationToken: token);
        await using var tool = new WebTool(fixture.RunDirectory, TimeSpan.FromMinutes(1));
        var root = (await tool.GetChildrenAsync(null, token)).Single();
        var app = (await tool.GetChildrenAsync(root.Id, token)).Single();
        var initial = await tool.CompleteAsync(new("http", "GET ", app.Id), 4, token);

        // Act
        var groups = await tool.GetChildrenAsync(app.Id, token);
        bool spec = openApi && !fail;
        var orders = groups.Single(node => node.Label == (spec ? "Orders" : "orders"));
        var operations = await tool.GetChildrenAsync(orders.Id, token);
        var get = operations.Single(node => node.Label.StartsWith("GET /orders/", StringComparison.Ordinal));
        var request = (await tool.InvokeAsync(new("cohesion.web", get.Actions.Single().Id, default, get.Id),
            cancellationToken: token)).OpenDocument.ShouldNotBeNull();
        var paths = await tool.CompleteAsync(new("http", "GET ", app.Id), 4, token);

        // Assert
        root.Label.ShouldBe("Running locally");
        app.Label.ShouldBe(WebFixture.Name);
        app.Description!.ShouldStartWith("http://127.0.0.1:");
        app.Properties!.Select(p => p.Name).ShouldBe(["PID", "Environment", "Cohesion version", "Endpoints"]);
        app.Properties![1].Value.ShouldBe("Local");
        initial.Items.ShouldContain(item => item.Label == "/orders/{id:int}");
        paths.Items.Select(item => item.Label).ShouldContain(spec ? "/orders/{id}" : "/orders/{id:int}");
        get.Label.ShouldBe(spec ? "GET /orders/{id}" : "GET /orders/{id:int}");
        get.Description.ShouldBe(spec ? "Find an order" : null);
        get.Actions[0].IsDefault.ShouldBeTrue();
        request.Language.ShouldBe("http");
        request.TargetNodeId.ShouldBe(app.Id);
        request.InitialText.ShouldBe("@id = \n\nGET /orders/{{id}}");
        if (fail)
        {
            groups[0].Context.ShouldBe("error");
            groups[0].Label.ShouldContain("/openapi/v1.json");
            groups[0].Label.ShouldContain("503");
        }
        else { groups.Count.ShouldBe(2); }
        var blank = await tool.InvokeAsync(new("cohesion.web", app.Actions.Single().Id, default, app.Id), cancellationToken: token);
        blank.OpenDocument.ShouldBe(new OpenDocumentView("http", app.Id, "GET /"));
        var error = await tool.ExecuteAsync(new("http", request.InitialText, app.Id), token);
        error.Views.Single().ShouldBeOfType<MessagesView>().Items.Single().Text.ShouldContain("id");
        var result = await tool.ExecuteAsync(new("http", request.InitialText.Replace("= ", "= 42"), app.Id), token);
        result.Views.OfType<TextView>().Single().Text.ShouldBe("Order 42");
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Expand: Multiple documents should load independently")]
    public async Task GetBranchAsync_MultipleDocuments_ShouldKeepBothCatalogsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var fixture = new WebFixture();
        await fixture.StartAsync(true, yaml: true, cancellationToken: token);
        await using var tool = new WebTool(fixture.RunDirectory, TimeSpan.FromMinutes(1));
        var app = (await tool.GetChildrenAsync("local", token)).Single();

        // Act
        var documents = await tool.GetChildrenAsync(app.Id, token);
        var first = await tool.GetBranchAsync(documents[0].Id, token);
        var second = await tool.GetBranchAsync(documents[1].Id, token);

        // Assert
        documents.Select(node => node.Label).ShouldBe(["/openapi/v1.json", "/docs/orders.yml"]);
        first.Parent.ShouldBeNull();
        second.Parent.ShouldBeNull();
        first.Children.Select(node => node.Label).ShouldBe(["default", "Orders"]);
        second.Children.Select(node => node.Label).ShouldBe(["default", "Orders"]);
        (await tool.GetChildrenAsync(first.Children[1].Id, token)).Count.ShouldBe(2);
        (await tool.GetChildrenAsync(second.Children[1].Id, token)).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Expand: A malformed document should leave the file routes usable")]
    public async Task LoadAsync_InvalidDocument_ShouldShowErrorAboveRoutesAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var fixture = new WebFixture();
        await fixture.StartAsync(false, cancellationToken: token);
        string folder = DevelopmentDirectory.EnumerateFolders(fixture.RunDirectory).Single();
        DevelopmentDirectory.TryReadFile(folder, WebDevelopmentFile.FileName, out _, out var content).ShouldBeTrue();
        WebDevelopmentFile.TryParse(content, out var web).ShouldBeTrue();

        // Act
        // The orders endpoint serves an array, which cannot be an OpenAPI document.
        var catalog = await ApiCatalog.LoadAsync("app", web.ShouldNotBeNull(), new("/orders", "json"), token);
        var children = catalog.Children("app")!;

        // Assert
        children[0].Context.ShouldBe("error");
        children[0].Label.ShouldContain("/orders");
        children[0].Label.ShouldContain("object");
        children[1].Label.ShouldBe("orders");
        var route = catalog.Children(children[1].Id)!.First();
        catalog.Request(route.Id)!.Render().ShouldBe("GET /orders");
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Execute: Should return status, headers and text in order through HTTP errors")]
    public async Task ExecuteAsync_Selection_ShouldSendGetAndPostThroughNotFoundAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var fixture = new WebFixture();
        await fixture.StartAsync(false, cancellationToken: token);
        await using var tool = new WebTool(fixture.RunDirectory, TimeSpan.FromMinutes(1));
        var app = (await tool.GetChildrenAsync("local", token)).Single();
        string url = app.Description!.Replace("127.0.0.1", "localhost");
        string text = "@id = 7\nGET /orders\n###\n/missing\n###\nPOST " + url +
            "/echo HTTP/1.1\nContent-Type: application/json\n\n{\"number\":{{id}}}";

        // Act
        var panel = await tool.ExecuteAsync(new("http", text, app.Id, 2, text.Length), token);
        var single = await tool.ExecuteAsync(new("http", text, app.Id, text.Length, text.Length), token);

        // Assert
        var properties = panel.Views.OfType<PropertiesView>().ToArray();
        properties.Select(view => view.Items.Single(p => p.Name == "Status").Value).ShouldBe(["200 OK", "404 Not Found", "200 OK"]);
        properties[0].Items.Select(p => p.Name).ShouldBe(["Method", "URL", "Status", "Elapsed", "Body size"]);
        var headers = panel.Views.OfType<TableView>().ToArray();
        headers.Select(table => table.Id).Distinct().Count().ShouldBe(3);
        headers[0].Columns.Select(column => column.Name).ShouldBe(["Name", "Value"]);
        headers[0].Rows.ShouldContain(row => row[0] == "Date");
        headers[2].Rows.ShouldContain(row => row[0] == "Content-Type" && row[1] == "application/json");
        var bodies = panel.Views.OfType<TextView>().ToArray();
        bodies[0].Text.ShouldContain("\"item\": \"Coffee\"");
        bodies[2].Text.ReplaceLineEndings("\n").ShouldBe("{\n  \"number\": 7\n}");
        single.Views.OfType<TextView>().Single().ShouldBe(bodies[2]);
        var missing = await tool.ExecuteAsync(new("http", "GET /{{missing}}", app.Id), token);
        var diagnostic = missing.Views.Single().ShouldBeOfType<MessagesView>().Items.Single();
        diagnostic.Text.ShouldContain("missing");
        diagnostic.Range.ShouldBe(new TextRange(0, 16));
    }

    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Web] - HTTPS: Should allow only development trust and name errors")]
    [InlineData(false, false, 2)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 1)]
    public async Task ExecuteAsync_Https_ShouldWarnOrApplyTransportPolicyAsync(bool expired, bool proceed, int responses)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        await using var fixture = new WebFixture();
        await fixture.StartAsync(false, https: true, expired: expired, cancellationToken: token);
        await using var tool = new WebTool(fixture.RunDirectory, TimeSpan.FromMinutes(1));
        var app = (await tool.GetChildrenAsync("local", token)).Single();
        string https = app.Properties!.Single(item => item.Name == "Endpoints").Value.Split('\n')
            .Single(url => url.StartsWith("https://", StringComparison.Ordinal));
        string text = $"GET {https}/orders HTTP/2\nX-Test: private-value\n###\nGET /orders";

        // Act
        var panel = await tool.ExecuteAsync(new("http", text, app.Id, 0, text.Length, proceed), token);

        // Assert
        panel.Views.OfType<PropertiesView>().Count().ShouldBe(responses);
        var message = panel.Views.OfType<MessagesView>().Single().Items.Single();
        message.Severity.ShouldBe(expired ? ToolMessageSeverity.Error : ToolMessageSeverity.Warning);
        message.Text.ShouldNotContain("private-value");
        if (!expired) { message.Text.ShouldContain("certificate"); }
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Scan: Ignore stale folders and keep the program when decoded fields match")]
    public async Task Scan_UnchangedWebFile_ShouldReuseLiveProgramAsync()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var process = Process.GetCurrentProcess();
            var manifest = new DevelopmentManifest(process.Id, process.StartTime.ToUniversalTime(), "Shop", "web", ["web.json"]);
            var file = new WebDevelopmentFile(["http://127.0.0.1:8080"], [], []);
            string Publish(int processId, DevelopmentManifest entry)
            {
                string folder = directory.CreateSubdirectory(DevelopmentDirectory.GetFolderName(processId, "Shop", "web", 0)).FullName;
                File.WriteAllBytes(Path.Combine(folder, WebDevelopmentFile.FileName), file.Serialize());
                File.WriteAllBytes(Path.Combine(folder, DevelopmentManifest.FileName), entry.Serialize());
                return folder;
            }

            string live = Publish(process.Id, manifest);
            Publish(int.MaxValue, manifest with { ProcessId = int.MaxValue });
            Publish(int.MaxValue - 1, manifest);
            await using var tree = new LocalWebTree(directory.FullName, TimeSpan.FromMinutes(1));
            var id = tree.Expand().ShouldHaveSingleItem().Id;
            var program = tree.Find(id).ShouldNotBeNull();

            // Act
            File.WriteAllText(Path.Combine(live, WebDevelopmentFile.FileName), """
                { "unknown": true, "routes": [], "endpoints": ["http://127.0.0.1:8080"], "schema": 1 }
                """);
            tree.Scan(notify: true);

            // Assert
            tree.Find(id).ShouldBeSameAs(program);
            directory.GetDirectories().Length.ShouldBe(3);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Web] - Poll: Should discover, update and retire a Web program")]
    public async Task WatchChangesAsync_UpdatedFile_ShouldNotifyAndRejectReusedPidAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var process = Process.GetCurrentProcess();
        var manifest = new DevelopmentManifest(process.Id, process.StartTime.ToUniversalTime(), "Test", "web", [WebDevelopmentFile.FileName]);
        var file = new WebDevelopmentFile(["http://127.0.0.1:8080"], [new(["GET"], "/old")], []);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var tool = new WebTool(directory.FullName, TimeSpan.FromMilliseconds(40));
            await using var changes = tool.WatchChangesAsync(token).GetAsyncEnumerator();
            (await tool.GetChildrenAsync("local", token)).ShouldBeEmpty();
            string folder = directory.CreateSubdirectory(DevelopmentDirectory.GetFolderName(process.Id, "Test", "web", 0)).FullName;
            string path = Path.Combine(folder, DevelopmentManifest.FileName);
            string webPath = Path.Combine(folder, WebDevelopmentFile.FileName);
            static void Publish(string path, byte[] bytes)
            {
                File.WriteAllBytes(path + ".tmp", bytes);
                File.Move(path + ".tmp", path, overwrite: true);
            }

            // Act
            Publish(webPath, file.Serialize());
            Publish(path, (manifest with { Files = ["other.json"] }).Serialize());
            (await tool.GetChildrenAsync("local", token)).ShouldBeEmpty();
            Publish(path, manifest.Serialize());
            (await changes.MoveNextAsync()).ShouldBeTrue();
            var app = (await tool.GetChildrenAsync("local", token)).Single();
            (await tool.GetChildrenAsync(app.Id, token)).Single().Label.ShouldBe("old");
            Publish(webPath, new WebDevelopmentFile(["http://127.0.0.1:8081"], [new(["GET"], "/new")], []).Serialize());

            // Assert
            (await changes.MoveNextAsync()).ShouldBeTrue();
            changes.Current!.Value.Value.ShouldBe("local");
            var updated = (await tool.GetChildrenAsync("local", token)).Single();
            updated.Id.ShouldBe(app.Id);
            updated.Description.ShouldBe("http://127.0.0.1:8081");
            var paths = await tool.CompleteAsync(new("http", "GET ", app.Id), 4, token);
            paths.Items.Single().Label.ShouldBe("/new");
            (await tool.GetChildrenAsync(app.Id, token)).Single().Label.ShouldBe("new");
            Publish(path, (manifest with { Application = "Renamed" }).Serialize());
            (await changes.MoveNextAsync()).ShouldBeTrue();
            (await tool.GetChildrenAsync("local", token)).Single().Label.ShouldBe("Renamed");
            Publish(path, (manifest with { ProcessStartTime = manifest.ProcessStartTime.AddMinutes(-1) }).Serialize());
            (await changes.MoveNextAsync()).ShouldBeTrue();
            File.Exists(path).ShouldBeTrue();
            (await tool.GetChildrenAsync("local", token)).ShouldBeEmpty();
            (await Should.ThrowAsync<ToolException>(() => tool.ExecuteAsync(new("http", "/", app.Id), token).AsTask()))
                .Code.ShouldBe(ToolErrorCode.UnknownNode);
        }
        finally { directory.Delete(recursive: true); }
    }
}
