using System;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Ide.Host.Internal;

namespace Assimalign.Cohesion.Ide.Host.Tests;

internal sealed class HostClient : IAsyncDisposable
{
    private readonly Pipe _requests = new();
    private readonly Pipe _responses = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(20));
    private int _nextId;

    internal FakeTool Tool { get; }
    internal Task Server { get; }
    internal CancellationToken Token => _timeout.Token;

    internal HostClient(FakeTool? tool = null, bool languageServer = false,
        Func<LanguageBindings, LanguageEndpoint>? createEndpoint = null)
    {
        Tool = tool ?? new FakeTool();
        if (createEndpoint is not null)
        {
            Server = ToolServer.RunAsync(_requests.Reader.AsStream(), _responses.Writer.AsStream(), [Tool], createEndpoint, Token);
            return;
        }
        Server = languageServer
            ? new LanguageServer(new LanguageBindings([Tool]), _responses.Writer.AsStream()).RunAsync(_requests.Reader.AsStream(), Token)
            : ToolServer.RunAsync(_requests.Reader.AsStream(), _responses.Writer.AsStream(), [Tool], Token);
    }

    internal Task<JsonElement> InitializeAsync(CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/initialize", """
            {"contractVersion":1,"clientName":"test","clientVersion":"0","settings":{"fake":{"key":7}}}
            """, cancellationToken);

    internal async Task<JsonElement> CallAsync(string method, string parameters = "{}",
        CancellationToken cancellationToken = default)
    {
        int id = ++_nextId;
        await SendAsync($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}","params":{{parameters}}}""", cancellationToken);
        JsonElement response = await ReadAsync(cancellationToken);
        response.GetProperty("jsonrpc").GetString().ShouldBe("2.0");
        response.GetProperty("id").GetInt32().ShouldBe(id);
        return response;
    }

    internal ValueTask SendAsync(string body, CancellationToken cancellationToken = default) =>
        RpcFraming.WriteAsync(_requests.Writer.AsStream(), Encoding.UTF8.GetBytes(body), cancellationToken);

    internal async Task<JsonElement> ReadAsync(CancellationToken cancellationToken = default)
    {
        byte[]? response = await RpcFraming.ReadAsync(_responses.Reader.AsStream(), cancellationToken);
        return JsonElement.Parse(response.ShouldNotBeNull());
    }

    internal async Task EndInputAsync(CancellationToken cancellationToken = default)
    {
        await _requests.Writer.CompleteAsync();
        await Server.WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        using (_timeout)
        {
            await EndInputAsync(Token);
            await _requests.Reader.CompleteAsync();
            await _responses.Writer.CompleteAsync();
            await _responses.Reader.CompleteAsync();
        }
    }
}
