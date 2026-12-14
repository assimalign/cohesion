using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Ide.Host;

namespace Assimalign.Cohesion.Ide.Database.Tests;

// The test shell gets all node and panel ids from framed responses. Language tests
// call the same instance through its in-process language API using those target ids.
internal sealed class DatabaseIde : IAsyncDisposable
{
    private const string toolId = "cohesion.database";
    private static readonly IdeJsonContext _json = IdeJsonContext.Default;
    private readonly Pipe _requests = new();
    private readonly Pipe _responses = new();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cohesion-ide-run-");
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Task _loop;
    private readonly List<TreeChanged> _changes = [];
    private int _nextId;

    internal DatabaseIde(CancellationToken cancellationToken)
    {
        _input = _responses.Reader.AsStream();
        _output = _requests.Writer.AsStream();
        Tool = new DatabaseTool(_directory.FullName, TimeSpan.FromMilliseconds(50));
        _loop = ToolServer.RunAsync(_requests.Reader.AsStream(), _responses.Writer.AsStream(),
            [Tool], cancellationToken);
    }

    internal DatabaseTool Tool { get; }

    internal IReadOnlyList<TreeChanged> Changes => _changes;

    internal ProgressNotification? LastProgress { get; private set; }

    internal async Task<ToolNode> InitializeAsync(JsonElement? settings = null, CancellationToken cancellationToken = default)
    {
        var request = new InitializeRequest(1, "Test IDE", "1",
            settings is { } value ? new Dictionary<string, JsonElement> { [toolId] = value } : null);
        var response = await CallAsync("cohesion/initialize", request, _json.InitializeRequest,
            _json.InitializeResult, cancellationToken);
        var descriptor = response.Tools.ShouldHaveSingleItem();
        descriptor.Id.ShouldBe(toolId);
        descriptor.Title.ShouldBe("Database");
        descriptor.Languages.ShouldNotBeNull().ShouldBe(
            [new QueryLanguage("sql", "SQL", "Sql"), new QueryLanguage("oql", "OQL", "Documents"),
                new QueryLanguage("gql", "GQL", "Graph")]);

        var roots = await ChildrenAsync(null, cancellationToken);
        roots.Select(node => node.Label).ShouldBe(["Running locally", "Connections"]);
        roots.Select(node => node.Id.Value).ShouldBe(["local", "connections"]);
        return roots[1];
    }

    internal async Task<ToolNode> ConnectAsync(string model, string endpoint, CancellationToken cancellationToken = default)
    {
        var root = await InitializeAsync(cancellationToken: cancellationToken);
        root.Actions.Single(action => action.Title == "Add connection").InvokesCommand.ShouldBeFalse();
        var panel = await OpenAsync(root, "Add connection", cancellationToken);
        var form = panel.Views.OfType<FormView>().ShouldHaveSingleItem();
        form.CommandId.ToString().ShouldBe("database.connection.add");
        var added = await InvokeAsync(root, form.CommandId, new JsonObject
        {
            ["name"] = "Test connection", ["endpoint"] = endpoint, ["database"] = "smoke", ["model"] = model
        }, panel.Id, cancellationToken);
        added.ChangedNodes.ShouldNotBeNull().ShouldContain(root.Id);

        var connection = (await ChildrenAsync(root, cancellationToken)).ShouldHaveSingleItem();
        connection.Label.ShouldBe("Test connection");
        connection.Description.ShouldBe(model);
        var database = (await ChildrenAsync(connection, cancellationToken)).ShouldHaveSingleItem();
        database.Label.ShouldBe("smoke");
        return database;
    }

    internal Task<IReadOnlyList<ToolNode>> ChildrenAsync(ToolNode? parent, CancellationToken cancellationToken = default)
        => CallAsync("cohesion/tree/children", new TreeChildren(toolId, parent?.Id),
            _json.TreeChildren, _json.ToolNodeList, cancellationToken);

    internal Task<TreeBranch> BranchAsync(ToolNode parent, CancellationToken cancellationToken = default)
        => CallAsync("cohesion/tree/branch", new TreeChildren(toolId, parent.Id),
            _json.TreeChildren, _json.TreeBranch, cancellationToken);

    internal Task<ToolPanel> OpenAsync(ToolNode node, string actionTitle, CancellationToken cancellationToken = default)
        => CallAsync("cohesion/panel/open",
            new PanelOpen(toolId, node.Id, node.Actions.Single(action => action.Title == actionTitle).Id),
            _json.PanelOpen, _json.ToolPanel, cancellationToken);

    internal Task<ToolCommandResult> InvokeAsync(ToolNode node, ToolActionId command, JsonObject? arguments = null,
        string? panelId = null, CancellationToken cancellationToken = default)
        => CallAsync("cohesion/command/invoke",
            new ToolCommand(toolId, command, JsonElement.Parse(arguments?.ToJsonString() ?? "{}"), node.Id, panelId),
            _json.ToolCommand, _json.ToolCommandResult, cancellationToken);

    internal async Task<OpenDocumentView> NewQueryAsync(ToolNode database, string language, CancellationToken cancellationToken = default)
    {
        string title = $"New {language.ToUpperInvariant()} query";
        var action = database.Actions.Single(action => action.Title == title);
        action.InvokesCommand.ShouldBeTrue();
        var result = await InvokeAsync(database, action.Id, cancellationToken: cancellationToken);
        var document = result.OpenDocument.ShouldNotBeNull();
        document.TargetNodeId.ShouldBe(database.Id);
        document.Language.ShouldBe(language);
        return document;
    }

    internal Task<ToolPanel> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken = default)
        => CallAsync("cohesion/query/execute", request, _json.QueryRequest, _json.ToolPanel, cancellationToken);

    internal async Task WaitForChangesAsync(int count, CancellationToken cancellationToken = default)
    {
        // A change can arrive on either side of the query response.
        while (_changes.Count < count)
        {
            var frame = await RpcFraming.ReadAsync(_input, cancellationToken);
            ReadChange(JsonElement.Parse(frame.ShouldNotBeNull()));
        }
    }

    private void ReadChange(JsonElement notification)
    {
        notification.GetProperty("method").GetString().ShouldBe("cohesion/tree/changed");
        _changes.Add(notification.GetProperty("params").Deserialize(_json.TreeChanged).ShouldNotBeNull());
    }

    private async Task<TResult> CallAsync<TRequest, TResult>(string method, TRequest parameters,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResult> resultType, CancellationToken cancellationToken = default)
        where TResult : class
    {
        LastProgress = null;
        var id = JsonElement.Parse((++_nextId).ToString(CultureInfo.InvariantCulture));
        var request = new RpcRequest("2.0", method, id, JsonSerializer.SerializeToElement(parameters, requestType));
        await RpcFraming.WriteAsync(_output, JsonSerializer.SerializeToUtf8Bytes(request, _json.RpcRequest), cancellationToken);
        while (true)
        {
            var frame = await RpcFraming.ReadAsync(_input, cancellationToken);
            var response = JsonElement.Parse(frame.ShouldNotBeNull());
            if (response.TryGetProperty("method", out var notification))
            {
                if (notification.GetString() == "cohesion/progress")
                {
                    LastProgress = response.GetProperty("params").Deserialize(_json.ProgressNotification).ShouldNotBeNull();
                    LastProgress.Id.GetInt32().ShouldBe(_nextId);
                }
                else
                {
                    ReadChange(response);
                }

                continue;
            }

            response.GetProperty("id").GetInt32().ShouldBe(_nextId);
            response.TryGetProperty("error", out var error).ShouldBeFalse(error.ToString());
            return response.GetProperty("result").Deserialize(resultType).ShouldNotBeNull();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _output.DisposeAsync();
        try
        {
            await _loop;
        }
        finally
        {
            _directory.Delete(recursive: true);
            await _input.DisposeAsync();
            await _requests.Reader.CompleteAsync();
            await _responses.Writer.CompleteAsync();
        }
    }
}
