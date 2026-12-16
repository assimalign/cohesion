using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide.Host.Internal;

namespace Assimalign.Cohesion.Ide.Host.Tests;

/// <summary>
/// Exercises the server through its framed duplex transport.
/// </summary>
public sealed class ToolServerTests
{
    private const string slowRequest = """
        {"jsonrpc":"2.0","id":"2","method":"cohesion/tree/children","params":{"toolId":"fake","parent":"slow"}}
        """;

    /// <summary>
    /// Row-major null indices always refer to the rows returned on this page.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Rows: Should rebase null cells for each page")]
    public void Read_NullCells_ShouldRebaseIndices()
    {
        // Arrange
        var store = new PanelStore();
        var rows = Enumerable.Repeat(new[] { "NULL", "NULL" }, TableView.FirstPageSize + 1).ToArray();
        var table = new TableView("t", [new("a", "Text"), new("b", "Text")], rows, rows.Length)
        {
            NullCells = [1, TableView.FirstPageSize * 2]
        };

        // Act
        var panel = store.Retain(new ToolPanel("p", "Data", [table]));
        var page = store.Read(new PanelRows("p", "t", TableView.FirstPageSize, 1));

        // Assert
        panel.Views.Single().ShouldBeOfType<TableView>().NullCells.ShouldBe([1]);
        page.NullCells.ShouldBe([0]);
        store.Read(new PanelRows("p", "t", 1, 1)).NullCells.ShouldBeNull();
    }

    /// <summary>
    /// Initialization must succeed before tools are accessible.
    /// </summary>
    /// <returns>The negotiation test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Initialize: Should enforce version and configure tools once")]
    public async Task Initialize_WithVersionRetry_ShouldAdvertiseConfiguredToolsAsync()
    {
        // Arrange
        await using var client = new HostClient();

        // Act
        JsonElement early = await client.CallAsync("cohesion/tree/children", """{"toolId":"fake"}""", client.Token);
        JsonElement refused = await client.CallAsync("cohesion/initialize",
            """{"contractVersion":9,"clientName":"test","clientVersion":"1"}""", client.Token);
        JsonElement initialized = await client.InitializeAsync(client.Token);
        JsonElement repeated = await client.InitializeAsync(client.Token);

        // Assert
        Error(early).ShouldBe(-32002);
        Error(refused).ShouldBe(-32003);
        Error(repeated).ShouldBe(-32600);
        JsonElement result = initialized.GetProperty("result");
        result.GetProperty("contractVersion").GetInt32().ShouldBe(1);
        result.TryGetProperty("languageServer", out _).ShouldBeFalse();
        result.GetProperty("hostVersion").GetString().ShouldNotBeNullOrWhiteSpace();
        JsonElement descriptor = result.GetProperty("tools").EnumerateArray().Single();
        descriptor.GetProperty("id").GetString().ShouldBe("fake");
        descriptor.GetProperty("languages")[0].GetProperty("id").GetString().ShouldBe("fake");
        client.Tool.Settings.GetProperty("key").GetInt32().ShouldBe(7);
    }

    /// <summary>
    /// A branch carries the same ordered nodes as the children request when the tool has no parent update.
    /// </summary>
    /// <returns>The tree response check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Tree: A branch should omit an unchanged parent")]
    public async Task Dispatch_BranchWithoutParentUpdate_ShouldReturnOnlyChildrenAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        const string request = """{"toolId":"fake"}""";

        // Act
        JsonElement children = await client.CallAsync("cohesion/tree/children", request, client.Token);
        JsonElement branch = await client.CallAsync("cohesion/tree/branch", request, client.Token);

        // Assert
        JsonElement result = branch.GetProperty("result");
        JsonElement.DeepEquals(result.GetProperty("children"), children.GetProperty("result")).ShouldBeTrue();
        result.TryGetProperty("parent", out _).ShouldBeFalse();
    }

    /// <summary>
    /// Malformed bodies have a known frame boundary and should leave the next request intact.
    /// </summary>
    /// <returns>The malformed frame test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Receive: Should distinguish parse errors and invalid requests")]
    public async Task Receive_WithMalformedMessages_ShouldResumeAtNextFrameAsync()
    {
        // Arrange
        await using var client = new HostClient();

        // Act
        await client.SendAsync("{", client.Token);
        await client.SendAsync("""{"jsonrpc":"1.0","method":"wrong","id":4}""", client.Token);
        JsonElement malformed = await client.ReadAsync(client.Token);
        JsonElement invalid = await client.ReadAsync(client.Token);
        JsonElement valid = await client.InitializeAsync(client.Token);

        // Assert
        malformed.GetProperty("id").ValueKind.ShouldBe(JsonValueKind.Null);
        Error(malformed).ShouldBe(-32700);
        Error(invalid).ShouldBe(-32600);
        valid.TryGetProperty("result", out _).ShouldBeTrue();
    }

    /// <summary>
    /// The host should map input errors and tool failures without terminating the session.
    /// </summary>
    /// <param name="method">Method under test.</param>
    /// <param name="parameters">The request parameters as JSON.</param>
    /// <param name="code">The expected protocol code.</param>
    /// <returns>The request error test.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Dispatch: Should return an error and remain responsive")]
    [InlineData("cohesion/unknown", "{}", -32601)]
    [InlineData("cohesion/shutdown", "5", -32602)]
    [InlineData("cohesion/tree/children", "{}", -32602)]
    [InlineData("cohesion/tree/children", """{"toolId":"unknown"}""", -32004)]
    [InlineData("cohesion/tree/children", """{"toolId":"fake","parent":"missing"}""", -32005)]
    [InlineData("cohesion/tree/children", """{"toolId":"fake","parent":"fault"}""", -32603)]
    [InlineData("cohesion/tree/branch", """{"toolId":"fake","parent":"missing"}""", -32005)]
    [InlineData("cohesion/panel/open", """{"toolId":"fake","actionId":"x","nodeId":null}""", -32602)]
    [InlineData("cohesion/panel/open", """{"toolId":"fake","actionId":" ","nodeId":"x"}""", -32602)]
    [InlineData("cohesion/command/invoke", """{"toolId":"fake","commandId":"x","arguments":[]}""", -32602)]
    [InlineData("cohesion/query/execute", """{"language":"fake","text":"","targetNodeId":"x","selectionEnd":2}""", -32602)]
    [InlineData("cohesion/panel/rows", """{"panelId":"p","tableId":"t","offset":-1,"count":1}""", -32602)]
    public async Task Dispatch_WithFailure_ShouldReportCodeAndContinueAsync(string method, string parameters, int code)
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);

        // Act
        JsonElement failed = await client.CallAsync(method, parameters, client.Token);
        JsonElement next = await client.CallAsync("cohesion/tree/children", """{"toolId":"fake"}""", client.Token);

        // Assert
        Error(failed).ShouldBe(code);
        failed.GetProperty("error").GetProperty("message").GetString().ShouldNotBeNullOrWhiteSpace();
        next.GetProperty("result")[0].GetProperty("id").GetString().ShouldBe("root");
    }

    /// <summary>
    /// String and numeric ids may be in flight at the same time.
    /// </summary>
    /// <returns>The concurrent request test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Cancel: Should interrupt one request and let another complete")]
    public async Task Cancel_WithConcurrentRequests_ShouldCancelOnlyTheNamedRequestAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        await client.SendAsync(slowRequest, client.Token);
        await client.Tool.Started.Task.WaitAsync(client.Token);

        // Act
        JsonElement concurrent = await client.CallAsync("cohesion/tree/children", """{"toolId":"fake"}""", client.Token);
        await client.SendAsync(slowRequest, client.Token);
        JsonElement duplicate = await client.ReadAsync(client.Token);
        await client.SendAsync("""{"jsonrpc":"2.0","id":"2","method":"cohesion/shutdown"}""", client.Token);
        JsonElement duplicateShutdown = await client.ReadAsync(client.Token);
        await client.SendAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":"\u0032"}}""", client.Token);
        JsonElement cancelled = await client.ReadAsync(client.Token);

        // Assert
        concurrent.GetProperty("result").GetArrayLength().ShouldBe(1);
        Error(duplicate).ShouldBe(-32600);
        Error(duplicateShutdown).ShouldBe(-32600);
        cancelled.GetProperty("id").GetString().ShouldBe("2");
        Error(cancelled).ShouldBe(-32800);
        client.Tool.Cancelled.ShouldBeTrue();
    }

    /// <summary>
    /// A shell can reuse an id immediately after reading its reply.
    /// </summary>
    /// <returns>The sequential request test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Dispatch: Should release the id before publishing the reply")]
    public async Task Dispatch_WithSequentialIdReuse_ShouldAcceptEveryRequestAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        const string request = """{"jsonrpc":"2.0","id":"same","method":"cohesion/tree/children","params":{"toolId":"fake"}}""";

        // Act and assert
        for (int index = 0; index < 200; index++)
        {
            await client.SendAsync(request, client.Token);
            JsonElement reply = await client.ReadAsync(client.Token);
            reply.GetProperty("id").GetString().ShouldBe("same");
            reply.TryGetProperty("result", out _).ShouldBeTrue();
        }
    }

    /// <summary>
    /// A burst of reports must finish before the command response, even if the tool keeps its reporter.
    /// </summary>
    /// <param name="id">The request id as a JSON literal.</param>
    /// <returns>The progress ordering test.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Invoke: Should throttle progress and deliver the last report before replying")]
    [InlineData("\"upload-1\"")]
    [InlineData("9007199254740993")]
    public async Task Invoke_WithProgressBurst_ShouldThrottleAndFlushBeforeResponseAsync(string id)
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        var updates = new List<JsonElement>();
        string request = $$$"""
            {"jsonrpc":"2.0","id":{{{id}}},"method":"cohesion/command/invoke",
             "params":{"toolId":"fake","commandId":"progress","arguments":{}}
            }
            """;

        // Act
        var elapsed = Stopwatch.StartNew();
        await client.SendAsync(request, client.Token);
        JsonElement frame;
        while ((frame = await client.ReadAsync(client.Token)).TryGetProperty("method", out _))
        {
            updates.Add(frame);
        }
        elapsed.Stop();
        client.Tool.Reporter.ShouldNotBeNull().Report(new ToolProgress(1001));
        JsonElement next = await client.CallAsync("cohesion/tree/children", """{"toolId":"fake"}""", client.Token);

        // Assert
        updates.Count.ShouldBeGreaterThanOrEqualTo(2);
        updates.Count.ShouldBeLessThan(1001);
        elapsed.Elapsed.TotalMilliseconds.ShouldBeGreaterThanOrEqualTo(100.0 * (updates.Count - 1));
        foreach (JsonElement update in updates)
        {
            update.TryGetProperty("id", out _).ShouldBeFalse();
            update.GetProperty("method").GetString().ShouldBe("cohesion/progress");
            JsonElement parameters = update.GetProperty("params");
            parameters.GetProperty("id").GetRawText().ShouldBe(id);
            parameters.GetProperty("total").GetInt64().ShouldBe(1000);
            parameters.GetProperty("text").GetString().ShouldBe("Uploading sample.bin");
        }
        updates[0].GetProperty("params").GetProperty("completed").GetInt64().ShouldBe(0);
        updates[^1].GetProperty("params").GetProperty("completed").GetInt64().ShouldBe(1000);
        frame.GetProperty("id").GetRawText().ShouldBe(id);
        frame.TryGetProperty("result", out _).ShouldBeTrue();
        next.TryGetProperty("result", out _).ShouldBeTrue();
    }

    /// <summary>
    /// The last progress value needs no second notification if the shell already received it.
    /// </summary>
    /// <returns>The duplicate report test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Invoke: Should suppress duplicate progress before a tool error")]
    public async Task Invoke_WithRepeatedProgress_ShouldSendOnlyOneUpdateBeforeErrorAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);

        // Act
        await client.SendAsync("""
            {"jsonrpc":"2.0","id":2,"method":"cohesion/command/invoke","params":{"toolId":"fake","commandId":"fail","arguments":{}}}
            """, client.Token);
        JsonElement update = await client.ReadAsync(client.Token);
        JsonElement reply = await client.ReadAsync(client.Token);

        // Assert
        update.GetProperty("method").GetString().ShouldBe("cohesion/progress");
        JsonElement parameters = update.GetProperty("params");
        parameters.GetProperty("completed").GetInt64().ShouldBe(42);
        parameters.TryGetProperty("total", out _).ShouldBeFalse();
        parameters.TryGetProperty("text", out _).ShouldBeFalse();
        Error(reply).ShouldBe(-32603);
    }

    /// <summary>
    /// Watches should identify both subtree and root invalidations without a request id.
    /// </summary>
    /// <returns>The notification test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Watch: Should forward node and root notifications")]
    public async Task Watch_WithChanges_ShouldForwardNotificationsAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);

        // Act
        client.Tool.Change(default(ToolNodeId));
        client.Tool.Change("folder");
        client.Tool.Change(null);
        JsonElement node = await client.ReadAsync(client.Token);
        JsonElement root = await client.ReadAsync(client.Token);

        // Assert
        node.TryGetProperty("id", out _).ShouldBeFalse();
        node.GetProperty("method").GetString().ShouldBe("cohesion/tree/changed");
        node.GetProperty("params").GetProperty("toolId").GetString().ShouldBe("fake");
        node.GetProperty("params").GetProperty("nodeId").GetString().ShouldBe("folder");
        root.GetProperty("params").GetProperty("nodeId").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    /// <summary>
    /// The first page and retained pages have separate limits.
    /// </summary>
    /// <returns>The result retention test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Rows: Should cap, page and release panel rows")]
    public async Task Rows_WithOversizedTable_ShouldWarnAndReleaseOnCloseAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        const string page = """{"panelId":"panel","tableId":"table","offset":9998,"count":8}""";

        // Act
        JsonElement opened = await client.CallAsync("cohesion/panel/open",
            """{"toolId":"fake","nodeId":"root","actionId":"open"}""", client.Token);
        JsonElement tail = await client.CallAsync("cohesion/panel/rows", page, client.Token);
        await client.SendAsync("""{"jsonrpc":"2.0","method":"cohesion/panel/close","params":{"panelId":"panel"}}""", client.Token);
        JsonElement released = await client.CallAsync("cohesion/panel/rows", page, client.Token);

        // Assert
        JsonElement views = opened.GetProperty("result").GetProperty("views");
        views[0].GetProperty("totalRowCount").GetInt32().ShouldBe(10_001);
        views[0].GetProperty("rows").GetArrayLength().ShouldBe(200);
        views[0].GetProperty("hasMore").GetBoolean().ShouldBeTrue();
        views[1].GetProperty("items")[1].GetProperty("severity").GetString().ShouldBe("warning");
        tail.GetProperty("result").GetProperty("rows").GetArrayLength().ShouldBe(2);
        tail.GetProperty("result").GetProperty("rows")[1][0].GetString().ShouldBe("9999");
        tail.GetProperty("result").GetProperty("hasMore").GetBoolean().ShouldBeFalse();
        Error(released).ShouldBe(-32602);
    }

    /// <summary>
    /// A command may replace the table retained for a previous query panel.
    /// </summary>
    /// <returns>The panel replacement test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Rows: Should replace query results with command results")]
    public async Task Rows_WithReplacementPanel_ShouldReturnOnlyNewResultsAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        const string page = """{"panelId":"panel","tableId":"table","offset":200,"count":1}""";

        // Act
        await client.CallAsync("cohesion/query/execute", """{"language":"fake","text":"x","targetNodeId":"panel"}""", client.Token);
        JsonElement original = await client.CallAsync("cohesion/panel/rows", page, client.Token);
        await client.CallAsync("cohesion/command/invoke", """{"toolId":"fake","commandId":"replace","arguments":{}}""", client.Token);
        JsonElement replaced = await client.CallAsync("cohesion/panel/rows", page, client.Token);

        // Assert
        original.GetProperty("result").GetProperty("rows")[0][0].GetString().ShouldBe("200");
        replaced.GetProperty("result").GetProperty("rows").GetArrayLength().ShouldBe(0);
        replaced.GetProperty("result").GetProperty("totalRowCount").GetInt32().ShouldBe(3);
    }

    /// <summary>
    /// Retaining a panel again renews its place in the store. Reading a page leaves it in place.
    /// </summary>
    /// <returns>The panel eviction test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Rows: Should keep the 32 most recently retained panels")]
    public async Task Rows_WithMoreThan32Panels_ShouldEvictByRetentionOrderAsync()
    {
        // Arrange
        static string Query(int id) => $$"""{"language":"fake","text":"x","targetNodeId":"p{{id}}"}""";
        static string Page(int id) => $$"""{"panelId":"p{{id}}","tableId":"table","offset":200,"count":1}""";
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        for (int id = 0; id < 32; id++)
        {
            JsonElement reply = await client.CallAsync("cohesion/query/execute", Query(id), client.Token);
            reply.GetProperty("result").GetProperty("id").GetString().ShouldBe($"p{id}");
        }

        // Act
        await client.CallAsync("cohesion/query/execute", Query(0), client.Token);
        JsonElement oldest = await client.CallAsync("cohesion/panel/rows", Page(1), client.Token);
        await client.CallAsync("cohesion/query/execute", Query(32), client.Token);
        JsonElement evicted = await client.CallAsync("cohesion/panel/rows", Page(1), client.Token);

        // Assert
        oldest.GetProperty("result").GetProperty("rows").GetArrayLength().ShouldBe(1);
        Error(evicted).ShouldBe(-32602);
        foreach (int id in new[] { 0, 2, 32 })
        {
            JsonElement retained = await client.CallAsync("cohesion/panel/rows", Page(id), client.Token);
            retained.GetProperty("result").GetProperty("rows")[0][0].GetString().ShouldBe("200");
        }
    }

    /// <summary>
    /// Shutdown drains outstanding work before freeing tools. Exit ends the stream loop.
    /// </summary>
    /// <returns>The shutdown and exit test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Shutdown: Should drain before disposal and wait for exit")]
    public async Task Shutdown_WithOutstandingRequest_ShouldCancelThenDisposeAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);
        await client.SendAsync(slowRequest, client.Token);
        await client.Tool.Started.Task.WaitAsync(client.Token);

        // Act
        await client.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"cohesion/shutdown"}""", client.Token);
        JsonElement cancelled = await client.ReadAsync(client.Token);
        JsonElement shutdown = await client.ReadAsync(client.Token);

        // Assert
        Error(cancelled).ShouldBe(-32800);
        shutdown.GetProperty("id").GetInt32().ShouldBe(3);
        shutdown.GetProperty("result").ValueKind.ShouldBe(JsonValueKind.Null);
        client.Tool.CancelledBeforeDisposal.ShouldBeTrue();
        client.Server.IsCompleted.ShouldBeFalse();
        await client.SendAsync("""{"jsonrpc":"2.0","method":"cohesion/exit"}""", client.Token);
        await client.Server.WaitAsync(client.Token);
        client.Tool.Disposals.ShouldBe(1);
    }

    /// <summary>
    /// An IDE crash may close the pipe without sending shutdown or exit.
    /// </summary>
    /// <returns>The end of input test.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Exit: Should release tools at end of input")]
    public async Task Exit_WithEndOfInput_ShouldDisposeToolsAsync()
    {
        // Arrange
        await using var client = new HostClient();
        await client.InitializeAsync(client.Token);

        // Act
        await client.EndInputAsync(client.Token);

        // Assert
        client.Tool.Disposals.ShouldBe(1);
    }

    private static int Error(JsonElement response) => response.GetProperty("error").GetProperty("code").GetInt32();
}
