using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

internal sealed class HostPeer : IAsyncDisposable
{
    private readonly Pipe _requests = new();
    private readonly Pipe _responses = new();
    private readonly Pipe _errors = new();
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));

    internal HostPeer(string? settingsPath = null)
    {
        Client = new HostClient(_responses.Reader.AsStream(), _requests.Writer.AsStream(), settingsPath,
            errors: new StreamReader(_errors.Reader.AsStream()));
    }

    internal HostClient Client { get; }
    internal CancellationToken Token => _timeout.Token;

    internal async Task<RpcRequest> ReadAsync(CancellationToken cancellationToken = default)
    {
        byte[]? body = await RpcFraming.ReadAsync(_requests.Reader.AsStream(), cancellationToken);
        return JsonSerializer.Deserialize(body.ShouldNotBeNull(), IdeJsonContext.Default.RpcRequest).ShouldNotBeNull();
    }

    internal ValueTask SendAsync(string json, CancellationToken cancellationToken = default) =>
        RpcFraming.WriteAsync(_responses.Writer.AsStream(), Encoding.UTF8.GetBytes(json), cancellationToken);

    internal ValueTask ReplyAsync(RpcRequest request, string result, CancellationToken cancellationToken = default) =>
        SendAsync($$"""{"jsonrpc":"2.0","id":{{request.Id}},"result":{{result}}}""", cancellationToken);

    internal async Task WriteErrorAsync(string line, CancellationToken cancellationToken = default)
        => await _errors.Writer.WriteAsync(Encoding.UTF8.GetBytes(line + Environment.NewLine), cancellationToken);

    internal async ValueTask EndOutputAsync()
    {
        await _responses.Writer.CompleteAsync();
        await _errors.Writer.CompleteAsync();
    }

    public async ValueTask DisposeAsync()
    {
        using (_timeout)
        {
            await EndOutputAsync();
            await Client.DisposeAsync();
            await _requests.Reader.CompleteAsync();
        }
    }
}
