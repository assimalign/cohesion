using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Ide.Tests;

/// <summary>
/// Checks the version 1 JSON shapes using only generated serialization metadata.
/// </summary>
public sealed class ProtocolTests
{
    private static readonly IdeJsonContext _json = IdeJsonContext.Default;

    /// <summary>
    /// Existing panels and unbound snapshots omit the new optional metadata.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Language: Should preserve optional version one wire shapes")]
    public void Serialize_OptionalColorMetadata_ShouldOmitAbsentValues()
    {
        // Arrange
        var table = new TableView("t", [], [], 0);
        var panel = new ToolPanel("p", "Title", [table]);
        IReadOnlyList<LanguageToken> tokens = [new(0, 4, LanguageTokenKind.Property)];

        // Act
        var data = JsonSerializer.SerializeToElement(panel, _json.ToolPanel);
        var page = JsonSerializer.SerializeToElement(new RowPage([], 0, false), _json.RowPage);
        var snapshot = JsonSerializer.SerializeToElement(new LanguageDocument("sql", ""), _json.LanguageDocument);
        var decoded = RoundTrip(tokens, _json.LanguageTokenList);

        // Assert
        data.TryGetProperty("modelIcon", out _).ShouldBeFalse();
        data.GetProperty("views")[0].TryGetProperty("nullCells", out _).ShouldBeFalse();
        page.TryGetProperty("nullCells", out _).ShouldBeFalse();
        snapshot.TryGetProperty("targetNodeId", out _).ShouldBeFalse();
        decoded.ShouldBe(tokens);
    }

    /// <summary>
    /// Preserves the order, discriminators and payloads of all nine view types.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Panel: Should preserve all view kinds and their display data")]
    public void Serialize_MixedViews_ShouldRoundTripEachKind()
    {
        var action = new ToolAction("transfer", "Transfer", "upload", InvokesCommand: true, AcceptsFiles: true);
        var choice = new ToolChoice("yes", "Yes");
        var panel = new ToolPanel("p", "Panel",
        [
            new ToolNode("db", "Data", "database", true, "database", [action], "Sql"),
            new TableView("t", [new TableColumn("Amount", "Int32", TableColumnAlignment.Right)], [["12"]], 2, true),
            new PropertiesView([new ToolProperty("Owner", "anonymous")]),
            new FormView("f", "Limit", [new FormField("n", "Rows", FormFieldKind.Choice, true, "1", ["1", "2"]),
                new FormField("file", "File", FormFieldKind.FilePath, Hint: "sample.txt")], "set", "Apply"),
            new MessagesView([new ToolMessage(ToolMessageSeverity.Info, "Inserted", 1.5, 1, new TextRange(3, 8))]),
            new FileTransferView(FileTransferDirection.Upload, "a.bin", "upload", Multiple: true),
            new OpenDocumentView("sql", "db", "SELECT 1;"),
            new ChoiceView("Continue?", "answer", [choice, new("no", "No")], "confirm"),
            new TextView("{\n  \"ok\": true\n}", "json")
        ]);

        ToolPanel copy = RoundTrip(panel, _json.ToolPanel);
        JsonElement views = JsonSerializer.SerializeToElement(copy, _json.ToolPanel).GetProperty("views");

        views.EnumerateArray().Select(view => view.GetProperty("kind").GetString()).ShouldBe(
            new[] { "node", "table", "properties", "form", "messages", "fileTransfer", "openDocument", "choice", "text" });
        views[0].GetProperty("actions")[0].GetProperty("acceptsFiles").GetBoolean().ShouldBeTrue();
        views[1].GetProperty("columns")[0].GetProperty("alignment").GetString().ShouldBe("right");
        views[3].GetProperty("fields")[1].GetProperty("kind").GetString().ShouldBe("filePath");
        views[4].GetProperty("items")[0].GetProperty("severity").GetString().ShouldBe("info");
        views[5].GetProperty("direction").GetString().ShouldBe("upload");
        views[5].GetProperty("multiple").GetBoolean().ShouldBeTrue();
        copy.Views[0].ShouldBeOfType<ToolNode>().Actions.Single().ShouldBe(action);
        copy.Views[1].ShouldBeOfType<TableView>().Rows[0][0].ShouldBe("12");
        copy.Views[3].ShouldBeOfType<FormView>().Fields[1].Hint.ShouldBe("sample.txt");
        copy.Views[4].ShouldBeOfType<MessagesView>().Items[0].Range.ShouldBe(new TextRange(3, 8));
        copy.Views[5].ShouldBeOfType<FileTransferView>().Multiple.ShouldBeTrue();
        copy.Views[6].ShouldBeOfType<OpenDocumentView>().TargetNodeId.Value.ShouldBe("db");
        copy.Views[8].ShouldBeOfType<TextView>().ShouldBe(panel.Views[8]);
        var question = copy.Views[7].ShouldBeOfType<ChoiceView>();
        question.Message.ShouldBe("Continue?");
        question.Field.ShouldBe("answer");
        question.CommandId.Value.ShouldBe("confirm");
        question.Choices.ShouldBe([choice, new("no", "No")]);
        RoundTrip(choice, _json.ToolChoice).ShouldBe(choice);
    }

    /// <summary>
    /// Checks that existing version 1 payloads can omit the new optional members.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Upload views: Should omit default capabilities and hints")]
    public void Serialize_DefaultUploadCapabilities_ShouldOmitNewOptionalMembers()
    {
        var panel = new ToolPanel("p", "Panel",
        [
            new ToolNode("db", "Data", "database", false, "database", [new("browse", "Browse", "table")]),
            new FileTransferView(FileTransferDirection.Download, "a.bin", "download"),
            new FormView("f", "Form", [new("name", "Name", FormFieldKind.Text)], "submit", "Submit"),
        ]);
        var json = JsonSerializer.SerializeToElement(panel, _json.ToolPanel).GetProperty("views");
        var copy = RoundTrip(panel, _json.ToolPanel);

        json[0].GetProperty("actions")[0].TryGetProperty("acceptsFiles", out _).ShouldBeFalse();
        json[1].TryGetProperty("multiple", out _).ShouldBeFalse();
        json[2].GetProperty("fields")[0].TryGetProperty("hint", out _).ShouldBeFalse();
        copy.Views[0].ShouldBeOfType<ToolNode>().Actions.Single().AcceptsFiles.ShouldBeFalse();
        copy.Views[1].ShouldBeOfType<FileTransferView>().Multiple.ShouldBeFalse();
    }

    /// <summary>
    /// Checks that each closed vocabulary accepts only its wire spellings.
    /// </summary>
    /// <param name="json">A view with an unknown, mis-cased or numeric enum value.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide] - Views: Should reject unknown vocabulary values")]
    [InlineData("""{"kind":"messages","items":[{"severity":"warn","text":"x"}]}""")]
    [InlineData("""{"kind":"messages","items":[{"severity":"Warning","text":"x"}]}""")]
    [InlineData("""{"kind":"messages","items":[{"severity":1,"text":"x"}]}""")]
    [InlineData("""{"kind":"table","id":"t","columns":[{"name":"x","typeName":"Int32","alignment":"end"}],"rows":[],"totalRowCount":0}""")]
    [InlineData("""{"kind":"form","id":"f","title":"T","fields":[{"id":"x","label":"X","kind":"toggle"}],"commandId":"set","submitLabel":"Apply"}""")]
    [InlineData("""{"kind":"fileTransfer","direction":"copy","suggestedFileName":"x","commandId":"transfer"}""")]
    public void Deserialize_UnknownViewValue_ShouldRejectIt(string json)
    {
        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(json, _json.ToolView));
    }

    /// <summary>
    /// Checks discriminators for concrete types serialized outside a panel.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Commands: Should include kind outside panel view lists")]
    public void Serialize_ConcreteViews_ShouldIncludeDiscriminators()
    {
        IReadOnlyList<ToolNode> nodes = [new ToolNode("db", "Data", "database", false, "database", [])];
        var result = new ToolCommandResult(new ToolPanel("p", "Panel", []),
            new ToolMessage(ToolMessageSeverity.Info, "Ready"), ["db"], new OpenDocumentView("oql", "db"));

        var tree = RoundTrip(nodes, _json.ToolNodeList);
        var command = RoundTrip(result, _json.ToolCommandResult);

        JsonSerializer.SerializeToElement(tree, _json.ToolNodeList)[0].GetProperty("kind").GetString().ShouldBe("node");
        JsonSerializer.SerializeToElement(command, _json.ToolCommandResult)
            .GetProperty("openDocument").GetProperty("kind").GetString().ShouldBe("openDocument");
    }

    /// <summary>
    /// Verifies that version 1 nodes can omit properties or carry them in display order.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Nodes: Should round trip optional ordered properties")]
    public void Serialize_NodesWithAndWithoutProperties_ShouldRoundTrip()
    {
        var table = new ToolNode("table", "Table", "table", true, "table", []);
        ToolProperty[] properties = [new("Position", "1"), new("Data type", "INTEGER")];
        var column = new ToolNode("column", "id", "column", false, "column", [], "integer", properties);
        IReadOnlyList<ToolNode> nodes = [table, column];

        var copy = RoundTrip(nodes, _json.ToolNodeList);
        var json = JsonSerializer.SerializeToElement(nodes, _json.ToolNodeList);

        json[0].TryGetProperty("description", out _).ShouldBeFalse();
        json[0].TryGetProperty("properties", out _).ShouldBeFalse();
        copy[0].Properties.ShouldBeNull();
        copy[1].Description.ShouldBe("integer");
        copy[1].Properties.ShouldNotBeNull().ShouldBe(properties);
    }

    /// <summary>
    /// Exercises the parameter and result metadata used during request dispatch.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Messages: Should round trip all method payloads with generated metadata")]
    public void Serialize_MethodPayloads_ShouldRetainParametersAndResults()
    {
        JsonElement settings = JsonElement.Parse("""{"connections":[]}""");
        var languages = new[] { new QueryLanguage("sql", "SQL", "Sql") };
        var tool = new ToolDescriptor("test", "Test", "database", languages);

        var initialize = RoundTrip(new InitializeRequest(1, "client", "2", new Dictionary<string, JsonElement>
        {
            ["test"] = settings
        }), _json.InitializeRequest);
        var result = RoundTrip(new InitializeResult(1, "3", [tool]), _json.InitializeResult);
        JsonSerializer.SerializeToElement(result, _json.InitializeResult).TryGetProperty("languageServer", out _).ShouldBeFalse();
        var listening = result with { LanguageServer = "/tmp/private/lsp" };
        RoundTrip(listening, _json.InitializeResult).LanguageServer.ShouldBe(listening.LanguageServer);
        var binding = new DocumentBind("untitled:sample.csql", "test", "sql", "db");
        RoundTrip(binding, _json.DocumentBind).ShouldBe(binding);
        RoundTrip(new DocumentUnbind(binding.Uri), _json.DocumentUnbind).Uri.ShouldBe(binding.Uri);
        RoundTrip(new TreeChildren("test", "db"), _json.TreeChildren).Parent!.Value.Value.ShouldBe("db");
        RoundTrip(new TreeChanged("test", "db"), _json.TreeChanged).NodeId!.Value.Value.ShouldBe("db");
        var progress = RoundTrip(new ProgressNotification(JsonElement.Parse("42"), 123, 456, "Uploading"),
            _json.ProgressNotification);
        progress.Id.GetInt32().ShouldBe(42);
        progress.Completed.ShouldBe(123);
        progress.Total.ShouldBe(456);
        progress.Text.ShouldBe("Uploading");
        RoundTrip(new PanelOpen("test", "db", "browse"), _json.PanelOpen).ActionId.Value.ShouldBe("browse");
        RoundTrip(new ToolCommand("test", "create", settings, "db", "p"), _json.ToolCommand)
            .Arguments.GetProperty("connections").GetArrayLength().ShouldBe(0);
        RoundTrip(new QueryRequest("sql", "SELECT 1", "db", 0, 8, true), _json.QueryRequest).SelectionEnd.ShouldBe(8);
        RoundTrip(new PanelRows("p", "t", 2, 1), _json.PanelRows).Offset.ShouldBe(2);
        RoundTrip(new RowPage([["item"]], 3, false), _json.RowPage).Rows[0][0].ShouldBe("item");
        RoundTrip(new PanelClose("p"), _json.PanelClose).PanelId.ShouldBe("p");
        RoundTrip(new CancelRequest(JsonElement.Parse("42")), _json.CancelRequest).Id.GetInt32().ShouldBe(42);

        initialize.Settings!["test"].GetProperty("connections").GetArrayLength().ShouldBe(0);
        result.Tools.Single().Languages!.Single().ShouldBe(languages[0]);
    }

    /// <summary>
    /// Checks the distinction between omitted notification ids and explicit JSON nulls.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Envelopes: Should distinguish notifications and explicit nulls")]
    public void Serialize_RpcEnvelopes_ShouldKeepRequiredNullsAndOmitUndefinedValues()
    {
        JsonElement id = JsonElement.Parse("\"r1\"");
        var payload = JsonSerializer.SerializeToElement(new TreeChanged("test", null), _json.TreeChanged);
        var error = new RpcError((int)ToolErrorCode.ParseError, "Invalid JSON");

        var request = RoundTrip(new RpcRequest("2.0", "cohesion/tree/children", id, payload), _json.RpcRequest);
        var exit = RoundTrip(new RpcRequest("2.0", "cohesion/exit"), _json.RpcRequest);
        var response = RoundTrip(new RpcResponse(id, null), _json.RpcResponse);
        var failure = RoundTrip(new RpcFailure(null, error), _json.RpcFailure);

        request.Id.GetString().ShouldBe("r1");
        request.Params.GetProperty("nodeId").ValueKind.ShouldBe(JsonValueKind.Null);
        exit.Id.ValueKind.ShouldBe(JsonValueKind.Undefined);
        JsonSerializer.Serialize(exit, _json.RpcRequest).ShouldBe("""{"jsonrpc":"2.0","method":"cohesion/exit"}""");
        JsonSerializer.SerializeToElement(response, _json.RpcResponse).GetProperty("result").ValueKind.ShouldBe(JsonValueKind.Null);
        JsonSerializer.SerializeToElement(failure, _json.RpcFailure).GetProperty("id").ValueKind.ShouldBe(JsonValueKind.Null);
        failure.Error.Code.ShouldBe(-32700);
    }

    /// <summary>
    /// Verifies identifier validation at the JSON boundary and ordinal comparison.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Identifiers: Should reject whitespace and compare exact spelling")]
    public void Deserialize_InvalidIdentifier_ShouldRejectIt()
    {
        const string json = """{"toolId":"db","nodeId":" ","actionId":"select"}""";

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize(json, _json.PanelOpen));
        ToolActionId.TryCreate("", out _).ShouldBeFalse();
        new ToolNodeId("A").ShouldNotBe(new ToolNodeId("a"));
    }

    private static T RoundTrip<T>(T value, JsonTypeInfo<T> metadata) where T : class
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, metadata);
        T copy = JsonSerializer.Deserialize(bytes, metadata).ShouldNotBeNull();
        JsonSerializer.SerializeToUtf8Bytes(copy, metadata).ShouldBe(bytes);
        return copy;
    }
}
