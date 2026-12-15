using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide.Host.Internal;

namespace Assimalign.Cohesion.Ide.Host.Tests;

/// <summary>Checks the LSP stream and its separation from the session protocol.</summary>
public sealed class LanguageServerTests
{
    private const string location = """{"textDocument":{"uri":"file:///tmp/a.csql"},"position":{"line":1,"character":3}}""";

    /// <summary>
    /// Checks the standard legend, relative deltas, range clipping and split lines.
    /// </summary>
    /// <returns>The semantic token request checks.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Semantic tokens: Should encode UTF-16 spans relative to token starts")]
    public async Task Run_SemanticTokens_ShouldSplitLinesAndEncodeRangeFromOriginAsync()
    {
        // Arrange
        await using var client = new HostClient(new ClassifyingLanguageTool(), languageServer: true);
        var token = client.Token;
        var init = await client.CallAsync("initialize", "{}", token);
        var options = init.GetProperty("result").GetProperty("capabilities").GetProperty("semanticTokensProvider");
        await OpenAsync(client, "SET /*📚\\r\\n\\nabc\\rxyz*/", token);

        // Act
        var full = await client.CallAsync("textDocument/semanticTokens/full",
            """{"textDocument":{"uri":"file:///tmp/a.csql"}}""", token);
        var range = await client.CallAsync("textDocument/semanticTokens/range", """
            {"textDocument":{"uri":"file:///tmp/a.csql"},"range":{"start":{"line":2,"character":1},"end":{"line":3,"character":2}}}
            """, token);

        // Assert
        options.GetProperty("full").GetBoolean().ShouldBeTrue();
        options.GetProperty("range").GetBoolean().ShouldBeTrue();
        options.GetProperty("legend").GetProperty("tokenTypes").GetRawText().ShouldBe(
            """["keyword","function","type","property","parameter","variable","string","number","comment","operator"]""");
        options.GetProperty("legend").GetProperty("tokenModifiers").GetArrayLength().ShouldBe(0);
        full.GetProperty("result").GetProperty("data").GetRawText().ShouldBe("[0,0,3,0,0,0,4,4,8,0,2,0,3,8,0,1,0,5,8,0]");
        range.GetProperty("result").GetProperty("data").GetRawText().ShouldBe("[2,1,2,8,0,1,0,2,8,0]");
    }

    /// <summary>
    /// Existing language tools that implement only editing support retain the default classification.
    /// </summary>
    /// <returns>The compatibility check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Classify: Should default to no tokens for existing tools")]
    public async Task Run_ClassifyWithoutImplementation_ShouldReturnEmptyListAsync()
    {
        // Arrange
        await using var client = new HostClient(new FakeLanguageTool());
        await client.InitializeAsync(client.Token);

        // Act
        var reply = await client.CallAsync("cohesion/language/classify",
            """{"language":"sql","text":"SELECT 1"}""", client.Token);

        // Assert
        reply.GetProperty("result").GetArrayLength().ShouldBe(0);
    }

    /// <summary>
    /// The tool channel serves classification directly from a bound or unbound snapshot.
    /// </summary>
    /// <returns>The tool request check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Classify: Should route snapshots independently of LSP")]
    public async Task Run_Classify_ShouldPassOptionalTargetAndRejectUnknownLanguageAsync()
    {
        // Arrange
        await using var client = new HostClient(new ClassifyingLanguageTool());
        var token = client.Token;
        await client.InitializeAsync(token);
        const string method = "cohesion/language/classify";

        // Act
        var bound = await client.CallAsync(method, """{"language":"sql","text":"orders","targetNodeId":"db"}""", token);
        var unbound = await client.CallAsync(method, """{"language":"gql","text":"SET /*"}""", token);
        var invalid = await client.CallAsync(method, """{"language":"other","text":"x"}""", token);

        // Assert
        bound.GetProperty("result").GetRawText().ShouldBe("""[{"start":0,"length":6,"kind":"type"}]""");
        unbound.GetProperty("result")[0].GetProperty("kind").GetString().ShouldBe("keyword");
        invalid.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32602);
    }

    /// <summary>A failed local listener leaves the initialized tool stream available.</summary>
    /// <returns>The initialization and tree check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Initialize: Should serve the tree after endpoint creation fails")]
    public async Task Initialize_EndpointCreationFails_ShouldStillServeTreeAsync()
    {
        // Arrange
        bool attempted = false;
        await using var host = new HostClient(new FakeLanguageTool(), createEndpoint: _ =>
        {
            attempted = true;
            throw new UnauthorizedAccessException();
        });

        // Act
        var initialize = await host.InitializeAsync(host.Token);
        var children = await host.CallAsync("cohesion/tree/children", """{"toolId":"fake"}""", host.Token);

        // Assert
        attempted.ShouldBeTrue();
        var result = initialize.GetProperty("result");
        result.GetProperty("contractVersion").GetInt32().ShouldBe(1);
        result.TryGetProperty("languageServer", out _).ShouldBeFalse();
        children.GetProperty("result")[0].GetProperty("id").GetString().ShouldBe("root");
    }

    /// <summary>Exercises full synchronization, UTF-16 conversion and push diagnostics.</summary>
    /// <returns>The lifetime check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Language: Should negotiate, debounce, complete, hover and shut down")]
    public async Task Run_FullDocumentChanges_ShouldPublishOnlyCurrentDiagnosticsAsync()
    {
        // Arrange
        await using var client = new HostClient(new FakeLanguageTool(), languageServer: true);
        var token = client.Token;
        var initialize = await client.CallAsync("initialize", "{}", token);
        var capabilities = initialize.GetProperty("result").GetProperty("capabilities");
        capabilities.GetProperty("positionEncoding").GetString().ShouldBe("utf-16");
        var sync = capabilities.GetProperty("textDocumentSync");
        sync.GetProperty("openClose").GetBoolean().ShouldBeTrue();
        sync.GetProperty("change").GetInt32().ShouldBe(1);
        capabilities.GetProperty("hoverProvider").GetBoolean().ShouldBeTrue();
        capabilities.GetProperty("completionProvider").GetProperty("triggerCharacters").GetRawText().ShouldBe("""[".",":"]""");
        await client.SendAsync("""{"jsonrpc":"2.0","method":"initialized","params":{}}""", token);
        await client.SendAsync("""{"jsonrpc":"2.0","method":"$/editorSpecific"}""", token);
        var watch = Stopwatch.StartNew();
        await OpenAsync(client, "one\\r\\n📚x", token);

        // Act
        var first = (await client.ReadAsync(token)).GetProperty("params");
        watch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(240));
        var problem = first.GetProperty("diagnostics")[0];
        problem.GetProperty("code").GetString().ShouldBe("TEST");
        var range = problem.GetProperty("range");
        range.GetProperty("start").GetProperty("line").GetInt32().ShouldBe(1);
        range.GetProperty("start").GetProperty("character").GetInt32().ShouldBe(2);
        range.GetProperty("end").GetProperty("character").GetInt32().ShouldBe(3);
        var list = (await client.CallAsync("textDocument/completion", location, token)).GetProperty("result");
        var hover = (await client.CallAsync("textDocument/hover", location, token)).GetProperty("result");

        // Assert
        list.GetProperty("isIncomplete").GetBoolean().ShouldBeTrue();
        list.GetProperty("items")[0].GetProperty("label").GetString().ShouldBe("sql");
        list.GetProperty("items")[0].GetProperty("insertText").GetString().ShouldBe("item8");
        hover.GetProperty("contents").GetProperty("kind").GetString().ShouldBe("markdown");
        hover.GetProperty("range").GetRawText().ShouldBe(range.GetRawText());

        await ChangeAsync(client, 2, "old", token);
        await ChangeAsync(client, 3, "new", token);
        var next = await client.ReadAsync(token);
        next.GetProperty("method").GetString().ShouldBe("textDocument/publishDiagnostics");
        next.GetProperty("params").GetProperty("version").GetInt32().ShouldBe(3);
        next.GetProperty("params").GetProperty("diagnostics")[0].GetProperty("message").GetString().ShouldBe("new");
        await ChangeAsync(client, 4, "ok", token);
        (await client.ReadAsync(token)).GetProperty("params").GetProperty("diagnostics").GetArrayLength().ShouldBe(0);
        await client.SendAsync("""
            {"jsonrpc":"2.0","method":"textDocument/didClose","params":{"textDocument":{"uri":"file:///tmp/a.csql"}}}
            """, token);
        (await client.ReadAsync(token)).GetProperty("params").GetProperty("diagnostics").GetArrayLength().ShouldBe(0);
        (await client.CallAsync("shutdown", "null", token)).GetProperty("result").ValueKind.ShouldBe(JsonValueKind.Null);
        await client.SendAsync("""{"jsonrpc":"2.0","method":"exit"}""", token);
        await client.Server.WaitAsync(token);
    }

    /// <summary>Bad requests, tool exceptions and cancellation leave the connection usable.</summary>
    /// <returns>The request isolation check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Language: Should isolate request errors and cancel in-flight work")]
    public async Task Run_CancelledCompletion_ShouldReturnRequestCancelledAndKeepServingAsync()
    {
        // Arrange
        await using var client = new HostClient(new FakeLanguageTool(), languageServer: true);
        var token = client.Token;
        await client.CallAsync("initialize", "{}", token);
        await OpenAsync(client, "slow", token);
        await client.SendAsync($$"""{"jsonrpc":"2.0","id":"slow","method":"textDocument/completion","params":{{location}}}""", token);
        await client.Tool.Started.Task.WaitAsync(token);

        // Act
        await client.SendAsync("""{"jsonrpc":"2.0","method":"$/cancelRequest","params":{"id":"slow"}}""", token);
        var cancelled = await client.ReadAsync(token);
        await ChangeAsync(client, 2, "fail", token);
        var failed = await client.CallAsync("textDocument/completion", location, token);
        await client.SendAsync("""{"jsonrpc":"2.0","method":"textDocument/didChange","params":{}}""", token);
        var unknown = await client.CallAsync("unknown", "{}", token);
        var invalid = await client.CallAsync("textDocument/hover", "{}", token);

        // Assert
        cancelled.GetProperty("id").GetString().ShouldBe("slow");
        cancelled.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32800);
        failed.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32603);
        unknown.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32601);
        invalid.GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32602);
    }

    /// <summary>Only an invalid frame boundary ends the connection.</summary>
    /// <returns>The malformed stream check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Language: Should report a malformed body and header")]
    public async Task Run_MalformedFrames_ShouldStopAtInvalidLengthAsync()
    {
        // Arrange
        using var input = new MemoryStream("Content-Length: 1\r\n\r\n{Content-Length: nope\r\n\r\n"u8.ToArray());
        using var output = new MemoryStream();
        var server = new LanguageServer(new LanguageBindings([]), output);

        // Act
        await server.RunAsync(input, CancellationToken.None);
        output.Position = 0;

        // Assert
        for (int i = 0; i < 2; i++)
        {
            var body = await RpcFraming.ReadAsync(output, CancellationToken.None);
            JsonElement.Parse(body.ShouldNotBeNull()).GetProperty("error").GetProperty("code").GetInt32().ShouldBe(-32700);
        }
    }

    /// <summary>File bindings normalize paths while non-file identities compare exactly.</summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Language: Should prefer bindings then extensions then language ids")]
    public void Resolve_EncodedFileAndUntitledUris_ShouldRespectIdentityAndPrecedence()
    {
        // Arrange
        var map = new LanguageBindings([new FakeLanguageTool()]);
        var file = new LspDocument("file:///tmp/test%20one.csql", "Cohesion.GQL", 1, "");
        var untitled = new LspDocument("untitled:test%20one", "cohesion-gql", 1, "");
        map.Bind(new DocumentBind("file:///tmp/a/../test one.csql", "fake", "oql", "db"));
        map.Bind(new DocumentBind(untitled.Uri, "fake", "sql", "scratch"));

        // Act and assert
        map.Resolve(file)!.Value.Document.ShouldBe(new LanguageDocument("oql", "", "db"));
        map.Unbind(new DocumentUnbind(file.Uri));
        map.Resolve(file)!.Value.Document.ShouldBe(new LanguageDocument("sql", "", null));
        map.Resolve(untitled)!.Value.Document.ShouldBe(new LanguageDocument("sql", "", "scratch"));
        map.Resolve(untitled with { Uri = "untitled:test one" })!.Value.Document.ShouldBe(new LanguageDocument("gql", "", null));
        map.Resolve(untitled with { Uri = "untitled:other", LanguageId = "Cohesion.OQL" })!.Value.Document.Language.ShouldBe("oql");
        if (OperatingSystem.IsWindows())
        {
            map.Bind(new DocumentBind("file:///C:/Sample.csql", "fake", "sql", "drive"));
            map.Resolve(file with { Uri = "file:///c%3A/sample.csql" })!.Value.Document.TargetNodeId!.Value.Value.ShouldBe("drive");
        }
    }

    /// <summary>Forces Disconnect to fail by closing the server stream during the first session.</summary>
    /// <returns>The named pipe recovery check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Language: Should recreate a pipe after a failed disconnect")]
    public async Task ListenPipe_FailedDisconnect_ShouldAcceptTheNextClientAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        // Keep the Unix socket path within the macOS limit when TMPDIR is long.
        string name = Guid.NewGuid().ToString("N")[..16];
        int sessions = 0;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = LanguageEndpoint.ListenPipeAsync(name, async (stream, token) =>
        {
            if (++sessions == 1)
            {
                stream.Dispose();
                closed.SetResult();
                return;
            }
            await stream.WriteAsync("ok"u8.ToArray(), token);
        }, timeout.Token);

        // Act
        try
        {
            using (var first = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await first.ConnectAsync(timeout.Token);
                await closed.Task.WaitAsync(timeout.Token);
            }
            using var second = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await second.ConnectAsync(timeout.Token);
            byte[] reply = new byte[2];
            await second.ReadExactlyAsync(reply, timeout.Token);

            // Assert
            Encoding.UTF8.GetString(reply).ShouldBe("ok");
            sessions.ShouldBe(2);
        }
        finally
        {
            await timeout.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => listener);
        }
    }

    /// <summary>Uses the real Unix listener with independent tool and language streams.</summary>
    /// <returns>The endpoint check.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Host] - Language: Should restrict the Unix socket, reconnect and clean up")]
    public async Task Initialize_UnixSocket_ShouldRefuseConcurrentClientsAndRemoveDirectoryAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        await using var host = new HostClient(new FakeLanguageTool());
        var token = host.Token;
        var result = (await host.InitializeAsync(token)).GetProperty("result");
        var path = result.GetProperty("languageServer").GetString().ShouldNotBeNull();
        string directory = Path.GetDirectoryName(path).ShouldNotBeNull();
        File.GetUnixFileMode(directory).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var address = new UnixDomainSocketEndPoint(path);
        await host.SendAsync("""
            {"jsonrpc":"2.0","method":"cohesion/document/bind","params":{"uri":"file:///tmp/a.csql","toolId":"fake","language":"gql","targetNodeId":"db"}}
            """, token);
        await host.CallAsync("cohesion/tree/children", """{"toolId":"fake"}""", token);

        // Act
        using (var first = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await first.ConnectAsync(address, token);
            using var stream = new NetworkStream(first);
            await RpcFraming.WriteAsync(stream, """{"jsonrpc":"2.0","id":1,"method":"initialize"}"""u8.ToArray(), token);
            (await RpcFraming.ReadAsync(stream, token)).ShouldNotBeNull();
            using var second = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await Should.ThrowAsync<SocketException>(async () => await second.ConnectAsync(address, token));
            await RpcFraming.WriteAsync(stream, Encoding.UTF8.GetBytes(Open("bound")), token);
            await RpcFraming.WriteAsync(stream, Encoding.UTF8.GetBytes(
                $$"""{"jsonrpc":"2.0","id":2,"method":"textDocument/completion","params":{{location}}}"""), token);
            var item = JsonElement.Parse((await RpcFraming.ReadAsync(stream, token)).ShouldNotBeNull())
                .GetProperty("result").GetProperty("items")[0];
            item.GetProperty("detail").GetString().ShouldBe("db");
            item.GetProperty("label").GetString().ShouldBe("gql");
        }
        while (!File.Exists(path))
        {
            await Task.Delay(10, token);
        }
        using var restarted = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await restarted.ConnectAsync(address, token);
        using var connection = new NetworkStream(restarted);
        await RpcFraming.WriteAsync(connection, """{"jsonrpc":"2.0","id":3,"method":"initialize"}"""u8.ToArray(), token);
        (await RpcFraming.ReadAsync(connection, token)).ShouldNotBeNull();
        await host.CallAsync("cohesion/shutdown", "{}", token);

        // Assert
        File.Exists(path).ShouldBeFalse();
        Directory.Exists(directory).ShouldBeFalse();
    }

    private static string Open(string text) => $$$"""
        {"jsonrpc":"2.0","method":"textDocument/didOpen","params":{
            "textDocument":{"uri":"file:///tmp/a.csql","version":1,"languageId":"cohesion-oql","text":"{{{text}}}"}
        }}
        """;

    private static ValueTask OpenAsync(HostClient client, string text, CancellationToken cancellationToken = default)
        => client.SendAsync(Open(text), cancellationToken);

    private static ValueTask ChangeAsync(HostClient client, int version, string text, CancellationToken cancellationToken = default)
        => client.SendAsync($$$"""
            {"jsonrpc":"2.0","method":"textDocument/didChange","params":{
                "textDocument":{"uri":"file:///tmp/a.csql","version":{{{version}}}},"contentChanges":[{"text":"{{{text}}}"}]
            }}
            """, cancellationToken);
}
