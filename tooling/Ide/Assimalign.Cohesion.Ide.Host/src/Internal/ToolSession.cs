using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Internal;

internal sealed class ToolSession
{
    private readonly IReadOnlyList<ITool> _tools;
    private readonly ChannelWriter<byte[]> _frames;
    private readonly Func<LanguageBindings, LanguageEndpoint> _createEndpoint;
    private readonly CancellationToken _transport;
    private readonly CancellationTokenSource _work;
    private readonly ToolRegistry _registry = new();
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly List<Task> _watchers = [];
    private LanguageBindings? _bindings;
    private LanguageEndpoint? _endpoint;
    private bool _initialized;
    private bool _stopped;

    internal ToolSession(IReadOnlyList<ITool> tools, ChannelWriter<byte[]> frames,
        Func<LanguageBindings, LanguageEndpoint> createEndpoint, CancellationToken transport)
    {
        _tools = tools;
        _frames = frames;
        _createEndpoint = createEndpoint;
        _transport = transport;
        _work = CancellationTokenSource.CreateLinkedTokenSource(transport);
    }

    internal async Task ReceiveAsync(Stream input, CancellationToken cancellationToken = default)
    {
        try
        {
            while (true)
            {
                byte[]? body;
                try
                {
                    body = await RpcFraming.ReadAsync(input, cancellationToken).ConfigureAwait(false);
                }
                catch (DecoderFallbackException exception)
                {
                    await _frames.WriteAsync(Failure(null, ToolErrorCode.ParseError, exception.Message), cancellationToken);
                    continue;
                }
                catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException)
                {
                    // Without a valid byte count there is no reliable next frame boundary.
                    await _frames.WriteAsync(Failure(null, ToolErrorCode.ParseError, exception.Message), cancellationToken);
                    return;
                }
                if (body is null)
                {
                    return;
                }

                RpcRequest request;
                string? key;
                try
                {
                    request = Parse(body, out key);
                }
                catch (JsonException exception)
                {
                    await _frames.WriteAsync(Failure(null, ToolErrorCode.ParseError, exception.Message), cancellationToken);
                    continue;
                }
                catch (ToolException exception)
                {
                    await _frames.WriteAsync(Failure(null, exception.Code, exception.Message), cancellationToken);
                    continue;
                }

                if (key is null)
                {
                    if (request.Method == "cohesion/exit")
                    {
                        return;
                    }
                    await NotifyAsync(request, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Lifecycle transitions and close notifications run in receive order. Tools run
                // off the read loop so even a synchronous tool cannot block a cancellation.
                if (_stopped)
                {
                    await _frames.WriteAsync(Failure(request.Id, ToolErrorCode.InvalidRequest,
                        ErrorMessages.SessionClosed), cancellationToken);
                }
                else if (IsPending(key))
                {
                    await _frames.WriteAsync(Failure(request.Id, ToolErrorCode.InvalidRequest,
                        ErrorMessages.RequestIdInUse), cancellationToken);
                }
                else if (!_initialized || request.Method is "cohesion/initialize" or "cohesion/shutdown")
                {
                    await RespondAsync(request, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    Start(request, key);
                }
            }
        }
        finally
        {
            try
            {
                await StopAsync().ConfigureAwait(false);
            }
            finally
            {
                _work.Dispose();
                _frames.TryComplete();
            }
        }
    }

    internal static RpcRequest Parse(byte[] body, out string? key)
    {
        using JsonDocument document = JsonDocument.Parse(body);
        try
        {
            RpcRequest? request = document.RootElement.Deserialize(IdeJsonContext.Default.RpcRequest);
            if (request is { Jsonrpc: "2.0" } && !string.IsNullOrWhiteSpace(request.Method) &&
                request.Id.ValueKind is JsonValueKind.Undefined or JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)
            {
                key = RequestKey(request.Id);
                return request;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // The JSON was well formed but did not describe a request with a valid id.
        }
        throw ToolException.Create(ToolErrorCode.InvalidRequest, ErrorMessages.InvalidRequest);
    }

    // A string id can be escaped differently in $/cancelRequest. Keep strings distinct from numbers.
    internal static string? RequestKey(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => "s:" + id.GetString(),
        JsonValueKind.Number or JsonValueKind.Null => id.GetRawText(),
        _ => null
    };

    // Only the input loop admits new requests. Worker tasks only remove entries.
    private bool IsPending(string key)
    {
        lock (_pending)
        {
            return _pending.ContainsKey(key);
        }
    }

    private void Start(RpcRequest request, string key)
    {
        lock (_pending)
        {
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_work.Token);
            Task reply = Task.Run(async () =>
            {
                using (cancellation)
                {
                    await RespondAsync(request, key, cancellation.Token).ConfigureAwait(false);
                }
            });
            _pending.Add(key, new PendingRequest(cancellation, reply));
        }
    }

    private async Task NotifyAsync(RpcRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            if (request.Method == "$/cancelRequest")
            {
                CancelRequest cancel = ToolRegistry.Read(request, IdeJsonContext.Default.CancelRequest);
                if (RequestKey(cancel.Id) is not string key)
                {
                    return;
                }
                Task? cancellation;
                lock (_pending)
                {
                    cancellation = _pending.GetValueOrDefault(key)?.Cancellation.CancelAsync();
                }
                if (cancellation is not null)
                {
                    await cancellation.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            else if (request.Method == "cohesion/document/bind")
            {
                _bindings?.Bind(ToolRegistry.Read(request, IdeJsonContext.Default.DocumentBind));
            }
            else if (request.Method == "cohesion/document/unbind")
            {
                _bindings?.Unbind(ToolRegistry.Read(request, IdeJsonContext.Default.DocumentUnbind));
            }
            else if (request.Method == "cohesion/panel/close")
            {
                _registry.ClosePanel(request);
            }
        }
        catch (Exception exception) when (exception is ToolException or AggregateException or InvalidOperationException or ArgumentException or IOException)
        {
            // Notifications never have response frames, including on parameter or callback errors.
            Console.Error.WriteLine(exception.Message);
        }
    }

    private async Task RespondAsync(RpcRequest request, string? key, CancellationToken cancellationToken = default)
    {
        byte[] response;
        bool startWatches = false;
        try
        {
            JsonElement? result;
            if (request.Method == "cohesion/initialize")
            {
                if (_initialized)
                {
                    throw ToolException.Create(ToolErrorCode.InvalidRequest, ErrorMessages.SessionAlreadyInitialized);
                }
                InitializeResult initialized = _registry.Initialize(request, _tools);
                var bindings = new LanguageBindings(_tools);
                if (bindings.Enabled)
                {
                    try
                    {
                        _endpoint = _createEndpoint(bindings);
                        _bindings = bindings;
                        initialized = initialized with { LanguageServer = _endpoint.Address };
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        // The tool stream is usable even when the local LSP transport is unavailable.
                        Console.Error.WriteLine($"Language server unavailable. {error.Message.ReplaceLineEndings(" ")}");
                    }
                }
                result = JsonSerializer.SerializeToElement(initialized, IdeJsonContext.Default.InitializeResult);
                _initialized = true;
                startWatches = true;
            }
            else if (!_initialized)
            {
                throw ToolException.Create(ToolErrorCode.NotInitialized, ErrorMessages.SessionNotInitialized);
            }
            else if (request.Method == "cohesion/shutdown")
            {
                if (request.Params.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
                {
                    throw ToolRegistry.InvalidParameters(request);
                }
                await StopAsync().ConfigureAwait(false);
                result = null;
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var progress = new RequestProgress(request.Id, _frames, _transport);
                result = await _registry.DispatchAsync(request, progress, cancellationToken).ConfigureAwait(false);
            }

            response = JsonSerializer.SerializeToUtf8Bytes(new RpcResponse(request.Id, result), IdeJsonContext.Default.RpcResponse);
        }
        catch (ToolException exception)
        {
            response = Failure(request.Id, exception.Code, exception.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            response = Failure(request.Id, ToolErrorCode.RequestCancelled, ErrorMessages.RequestCancelled);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // This is the isolation boundary for every tool. Their exception families are open.
            response = Failure(request.Id, ToolErrorCode.InternalError, exception.Message);
        }

        // Cancellation stops a tool, but the IDE still needs the response carrying its request id.
        if (key is not null)
        {
            // A fast client can reuse an id as soon as it sees the reply. Publish the reply
            // and retire the id under the same lock used to admit the next request.
            while (await _frames.WaitToWriteAsync(_transport).ConfigureAwait(false))
            {
                lock (_pending)
                {
                    if (_frames.TryWrite(response))
                    {
                        _pending.Remove(key);
                        return;
                    }
                }
            }
            return;
        }

        await _frames.WriteAsync(response, _transport).ConfigureAwait(false);
        if (startWatches)
        {
            foreach (ITool tool in _tools)
            {
                _watchers.Add(Task.Run(() => WatchAsync(tool, _work.Token)));
            }
        }
    }

    private async Task WatchAsync(ITool tool, CancellationToken cancellationToken = default)
    {
        try
        {
            await foreach (ToolNodeId? node in tool.WatchChangesAsync(cancellationToken).ConfigureAwait(false))
            {
                // Only an explicit null can invalidate the root.
                if (node is { Value: null })
                {
                    continue;
                }
                TreeChanged change = new(tool.Descriptor.Id, node);
                var notification = new RpcRequest("2.0", "cohesion/tree/changed",
                    Params: JsonSerializer.SerializeToElement(change, IdeJsonContext.Default.TreeChanged));
                await _frames.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(notification, IdeJsonContext.Default.RpcRequest),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A faulty tool's watcher cannot interrupt the other subscriptions.
            Console.Error.WriteLine(exception.Message);
        }
    }

    private async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped)
        {
            return;
        }
        _stopped = true;
        try
        {
            await _work.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException exception)
        {
            Console.Error.WriteLine(exception.Message);
        }

        Task[] pending;
        lock (_pending)
        {
            pending = [.. _pending.Values.Select(request => request.Reply), .. _watchers];
        }
        try
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_transport.IsCancellationRequested)
        {
        }
        if (_endpoint is not null)
        {
            await _endpoint.DisposeAsync().ConfigureAwait(false);
            _bindings = null;
        }
        _registry.Clear();
        foreach (ITool tool in _tools)
        {
            try
            {
                await tool.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // All tools must receive disposal, even when one fails during cleanup.
                Console.Error.WriteLine(exception.Message);
            }
        }
    }

    internal static byte[] Failure(JsonElement? id, ToolErrorCode code, string message) =>
        JsonSerializer.SerializeToUtf8Bytes(new RpcFailure(id, new RpcError((int)code, message)), IdeJsonContext.Default.RpcFailure);

    private sealed record PendingRequest(CancellationTokenSource Cancellation, Task Reply);
}
