using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Exercises the shell's half of the protocol with a scripted peer and the published executable.
/// </summary>
public sealed class HostClientTests
{
    /// <summary>
    /// Settings travel under their original tool ids, and the host acknowledges shutdown before exit.
    /// </summary>
    /// <returns>The session handshake.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Initialize: Should forward settings and shut down in order")]
    public async Task Initialize_WithSettings_ShouldNegotiateAndDrainAsync()
    {
        // Arrange
        string path = Path.GetTempFileName();
        try
        {
            await using var peer = new HostPeer(path);
            await File.WriteAllTextAsync(path, """{"sample":{"key":"café"}}""", peer.Token);
            string? crash = null;
            peer.Client.Disconnected += reason => crash = reason;

            // Act
            Task<InitializeResult> starting = peer.Client.InitializeAsync(peer.Token);
            RpcRequest initialize = await peer.ReadAsync(peer.Token);
            await peer.ReplyAsync(initialize, """{"contractVersion":1,"hostVersion":"1","tools":[]}""", peer.Token);
            InitializeResult result = await starting;
            Task stopping = peer.Client.DisposeAsync().AsTask();
            RpcRequest shutdown = await peer.ReadAsync(peer.Token);
            await peer.ReplyAsync(shutdown, "null", peer.Token);
            RpcRequest exit = await peer.ReadAsync(peer.Token);
            await peer.EndOutputAsync();
            await stopping.WaitAsync(peer.Token);

            // Assert
            initialize.Method.ShouldBe("cohesion/initialize");
            initialize.Params.GetProperty("contractVersion").GetInt32().ShouldBe(RpcRequest.ContractVersion);
            initialize.Params.GetProperty("settings").GetProperty("sample").GetProperty("key").GetString().ShouldBe("café");
            result.HostVersion.ShouldBe("1");
            shutdown.Method.ShouldBe("cohesion/shutdown");
            shutdown.Id.ValueKind.ShouldBe(JsonValueKind.Number);
            exit.Method.ShouldBe("cohesion/exit");
            exit.Id.ValueKind.ShouldBe(JsonValueKind.Undefined);
            crash.ShouldBeNull();
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Interleaved notifications cannot consume another request's reply or change its error code.
    /// </summary>
    /// <returns>The concurrent dispatch check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Dispatch: Should correlate reversed replies and forward notifications")]
    public async Task Dispatch_WithInterleavedNotifications_ShouldMatchRequestIdsAsync()
    {
        // Arrange
        await using var peer = new HostPeer();
        TreeChanged? change = null;
        ProgressNotification? progress = null;
        peer.Client.TreeChanged += value => change = value;
        peer.Client.Progress += value => progress = value;
        var first = peer.Client.GetChildrenAsync(new("sample"), peer.Token);
        var second = peer.Client.InvokeAsync(new("sample", "run", JsonElement.Parse("{}")), peer.Token);
        RpcRequest children = await peer.ReadAsync(peer.Token);
        RpcRequest command = await peer.ReadAsync(peer.Token);

        // Act
        await peer.SendAsync("""
            {"jsonrpc":"2.0","method":"cohesion/tree/changed","params":{"toolId":"sample","nodeId":null}}
            """, peer.Token);
        await peer.SendAsync($$$"""
            {"jsonrpc":"2.0","method":"cohesion/progress","params":{"id":{{{command.Id}}},"completed":7,"total":9}}
            """, peer.Token);
        await peer.ReplyAsync(command, """{"changedNodes":["updated"]}""", peer.Token);
        await peer.SendAsync($$$"""
            {"jsonrpc":"2.0","id":{{{children.Id}}},"error":{"code":-32005,"message":"Unknown node"}}
            """, peer.Token);
        ToolException failure = await Should.ThrowAsync<ToolException>(first);
        ToolCommandResult result = await second;

        // Assert
        children.Method.ShouldBe("cohesion/tree/children");
        command.Method.ShouldBe("cohesion/command/invoke");
        result.ChangedNodes.ShouldNotBeNull().ShouldHaveSingleItem().Value.ShouldBe("updated");
        failure.Code.ShouldBe(ToolErrorCode.UnknownNode);
        failure.Message.ShouldBe("Unknown node");
        change.ShouldNotBeNull().ToolId.ShouldBe("sample");
        change.NodeId.ShouldBeNull();
        progress.ShouldNotBeNull().Id.GetInt64().ShouldBe(command.Id.GetInt64());
        progress.Completed.ShouldBe(7);
        progress.Total.ShouldBe(9);
    }

    /// <summary>
    /// A cancelled query still has a reply on the wire. It must leave subsequent panel requests intact.
    /// </summary>
    /// <returns>The cancellation and paging check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Cancel: Should target one request and ignore its late reply")]
    public async Task Cancel_WithPendingQuery_ShouldKeepPagingAndClosingAsync()
    {
        // Arrange
        await using var peer = new HostPeer();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
        var query = peer.Client.ExecuteQueryAsync(new("sql", "SELECT 42", "target"), cancel.Token);
        RpcRequest request = await peer.ReadAsync(peer.Token);

        // Act
        await cancel.CancelAsync();
        RpcRequest notification = await peer.ReadAsync(peer.Token);
        await Should.ThrowAsync<OperationCanceledException>(query);
        var paging = peer.Client.GetRowsAsync(new("panel", "table", 200, 200), peer.Token);
        RpcRequest page = await peer.ReadAsync(peer.Token);
        await peer.SendAsync($$$"""
            {"jsonrpc":"2.0","id":{{{request.Id}}},"error":{"code":-32800,"message":"Cancelled"}}
            """, peer.Token);
        await peer.ReplyAsync(page, """{"rows":[["last"]],"totalRowCount":201,"hasMore":false}""", peer.Token);
        RowPage rows = await paging;
        await peer.Client.ClosePanelAsync(new("panel"), peer.Token);
        RpcRequest close = await peer.ReadAsync(peer.Token);

        // Assert
        request.Method.ShouldBe("cohesion/query/execute");
        notification.Method.ShouldBe("$/cancelRequest");
        notification.Id.ValueKind.ShouldBe(JsonValueKind.Undefined);
        notification.Params.GetProperty("id").GetInt64().ShouldBe(request.Id.GetInt64());
        page.Method.ShouldBe("cohesion/panel/rows");
        rows.Rows.Single().Single().ShouldBe("last");
        close.Method.ShouldBe("cohesion/panel/close");
        close.Id.ValueKind.ShouldBe(JsonValueKind.Undefined);
        close.Params.GetProperty("panelId").GetString().ShouldBe("panel");
    }

    /// <summary>
    /// A cancelled transfer can return a status and refreshed rows for the original panel.
    /// </summary>
    /// <returns>The file batch cancellation check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Cancel upload: Should keep the batch reply and refreshed panel")]
    public async Task Cancel_WithPendingFileBatch_ShouldReturnCompletionAsync()
    {
        await using var peer = new HostPeer();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(peer.Token);
        var upload = peer.Client.InvokeWithCancellationResultAsync(
            new("sample", "transfer", JsonElement.Parse("{}"), "target", "list"), cancel.Token);
        RpcRequest request = await peer.ReadAsync(peer.Token);

        await cancel.CancelAsync();
        RpcRequest notification = await peer.ReadAsync(peer.Token);
        await peer.ReplyAsync(request, """
            {"panel":{"id":"list","title":"Files","views":[]},"message":{"severity":"warning","text":"Cancelled after 1 of 3 blobs."}}
            """, peer.Token);
        var result = await upload.WaitAsync(peer.Token);

        notification.Method.ShouldBe("$/cancelRequest");
        notification.Params.GetProperty("id").GetInt64().ShouldBe(request.Id.GetInt64());
        result.Message.ShouldNotBeNull().Severity.ShouldBe(ToolMessageSeverity.Warning);
        result.Panel.ShouldNotBeNull().Id.ShouldBe("list");
    }

    /// <summary>
    /// A missing peer must release every caller and tell the window to offer a restart.
    /// </summary>
    /// <returns>The disconnect check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Disconnect: Should fail pending requests on unexpected EOF")]
    public async Task Disconnect_WithOutstandingCalls_ShouldSignalCrashAsync()
    {
        // Arrange
        await using var peer = new HostPeer();
        var crash = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Client.Disconnected += message => crash.TrySetResult(message);
        var first = peer.Client.GetChildrenAsync(new("sample"), peer.Token);
        var second = peer.Client.OpenPanelAsync(new("sample", "root", "open"), peer.Token);
        await peer.ReadAsync(peer.Token);
        await peer.ReadAsync(peer.Token);

        // Act
        await peer.EndOutputAsync();

        // Assert
        (await crash.Task.WaitAsync(peer.Token)).ShouldNotBeNullOrWhiteSpace();
        await Should.ThrowAsync<IOException>(first);
        await Should.ThrowAsync<IOException>(second);
        await Should.ThrowAsync<IOException>(() => peer.Client.InitializeAsync(peer.Token));
    }

    /// <summary>
    /// A crash includes the tail of the diagnostic stream in the restart message.
    /// </summary>
    /// <returns>The diagnostic pipe check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Disconnect: Should retain the last fifty stderr lines in order")]
    public async Task Disconnect_WithStderr_ShouldIncludeOnlyTheLastFiftyLinesAsync()
    {
        // Arrange
        await using var peer = new HostPeer();
        var crash = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Client.Disconnected += message => crash.TrySetResult(message);
        var pending = peer.Client.GetChildrenAsync(new("sample"), peer.Token);
        await peer.ReadAsync(peer.Token);

        // Act
        for (int i = 1; i <= 55; i++)
        {
            await peer.WriteErrorAsync($"diagnostic {i}", peer.Token);
        }
        await peer.EndOutputAsync();
        string message = await crash.Task.WaitAsync(peer.Token);

        // Assert
        message.Split(Environment.NewLine).Skip(1).ShouldBe(Enumerable.Range(6, 50).Select(i => $"diagnostic {i}"));
        (await Should.ThrowAsync<IOException>(pending)).Message.ShouldBe(message);
    }

    /// <summary>
    /// Runs the NativeAOT host with isolated settings and checks its normal process exit.
    /// </summary>
    /// <returns>The published process smoke test.</returns>
    [WindowsFact(DisplayName = "Cohesion Test [VisualStudio] - Start: Should initialize, list roots and exit the published host")]
    public async Task Start_WithPublishedHost_ShouldReadRootsAndExitCleanlyAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // A single-RID build can intentionally package only x64 on an Arm64 developer machine.
        string executable = File.Exists(HostClient.ExecutablePath) ? HostClient.ExecutablePath :
            Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "host"),
                "Assimalign.Cohesion.Ide.Host.exe", SearchOption.AllDirectories).Single();
        await using var client = HostClient.Start(executable, Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));

        // Act
        InitializeResult result = await client.InitializeAsync(timeout.Token);
        ToolDescriptor tool = result.Tools.Single(item => item.Id == "cohesion.database");
        var roots = await client.GetChildrenAsync(new(tool.Id), timeout.Token);
        ToolNode connections = roots.Single(node => node.Label == "Connections");
        ToolAction add = connections.Actions.Single(action => action.IsDefault);
        ToolPanel panel = await client.OpenPanelAsync(new(tool.Id, connections.Id, add.Id), timeout.Token);
        await client.ClosePanelAsync(new(panel.Id), timeout.Token);
        await client.DisposeAsync();

        // Assert
        result.ContractVersion.ShouldBe(RpcRequest.ContractVersion);
        roots.Select(node => node.Label).ShouldBe(["Running locally", "Connections"]);
        panel.Views.ShouldHaveSingleItem().ShouldBeOfType<FormView>();
        client.ExitCode.ShouldBe(0);
    }
}
