using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Internal;

// One LSP connection. Only the reader changes documents. Each worker holds its original snapshot.
internal sealed class LanguageServer
{
    private static readonly LanguageJsonContext _json = LanguageJsonContext.Default;
    private readonly LanguageBindings _bindings;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Dictionary<string, Snapshot> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
    private readonly List<Task> _workers = [];
    private readonly CancellationTokenSource _connection = new();
    private bool _initialized;
    private bool _shutdown;

    internal LanguageServer(LanguageBindings bindings, Stream output)
    {
        _bindings = bindings;
        _output = output;
    }

    internal async Task RunAsync(Stream input, CancellationToken cancellationToken = default)
    {
        using var writer = _writer;
        using var connection = _connection;
        using var registration = cancellationToken.Register(connection.Cancel);
        try
        {
            while (!_connection.IsCancellationRequested)
            {
                RpcRequest request;
                string? key;
                try
                {
                    byte[]? body = await RpcFraming.ReadAsync(input, _connection.Token).ConfigureAwait(false);
                    if (body is null)
                    {
                        break;
                    }
                    request = ToolSession.Parse(body, out key);
                }
                catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
                {
                    await ErrorAsync(null, ToolErrorCode.ParseError, error.Message).ConfigureAwait(false);
                    break;
                }
                catch (Exception error) when (error is DecoderFallbackException or JsonException or ToolException)
                {
                    await ErrorAsync(null, error is ToolException tool ? tool.Code : ToolErrorCode.ParseError,
                        error.Message).ConfigureAwait(false);
                    continue;
                }

                if (key is null && request.Method == "exit")
                {
                    break;
                }
                _workers.RemoveAll(static task => task.IsCompletedSuccessfully);
                try
                {
                    if (key is null)
                    {
                        await NotifyAsync(request).ConfigureAwait(false);
                    }
                    else
                    {
                        await RequestAsync(request, key).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (error is ToolException or ArgumentException or InvalidOperationException
                    or JsonException or UriFormatException)
                {
                    if (key is not null)
                    {
                        await ErrorAsync(request.Id, ToolErrorCode.InvalidParams, error.Message).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            await _connection.CancelAsync().ConfigureAwait(false);
            await DrainAsync().ConfigureAwait(false);
        }
    }

    private async Task RequestAsync(RpcRequest request, string key)
    {
        if (_shutdown || (_initialized && request.Method == "initialize"))
        {
            await ErrorAsync(request.Id, ToolErrorCode.InvalidRequest, ErrorMessages.InvalidRequest).ConfigureAwait(false);
            return;
        }
        if (request.Method == "initialize")
        {
            var result = new LspInitialize(new LspCapabilities("utf-16", new LspSync(true, 1),
                new LspCompletionOptions([".", ":"]), true, new LspSemanticOptions(
                    new LspLegend([.. Enum.GetNames<LanguageTokenKind>().Select(JsonNamingPolicy.CamelCase.ConvertName)], []),
                    Full: true, Range: true)));
            await ReplyAsync(request.Id, JsonSerializer.SerializeToElement(result, _json.LspInitialize)).ConfigureAwait(false);
            _initialized = true;
            return;
        }
        if (!_initialized)
        {
            await ErrorAsync(request.Id, ToolErrorCode.NotInitialized, ErrorMessages.SessionNotInitialized).ConfigureAwait(false);
            return;
        }
        if (request.Method == "shutdown")
        {
            _shutdown = true;
            await DrainAsync().ConfigureAwait(false);
            await ReplyAsync(request.Id, null).ConfigureAwait(false);
            return;
        }
        LspPosition? position = null;
        LspRange? range = null;
        string uri;
        if (request.Method is "textDocument/semanticTokens/full" or "textDocument/semanticTokens/range")
        {
            var tokens = ToolRegistry.Read(request, _json.LspTokenRequest);
            uri = tokens.TextDocument.Uri;
            if (request.Method == "textDocument/semanticTokens/range")
            {
                range = tokens.Range ?? throw ToolRegistry.InvalidParameters(request);
            }
        }
        else if (request.Method is "textDocument/completion" or "textDocument/hover")
        {
            var location = ToolRegistry.Read(request, _json.LspLocation);
            uri = location.TextDocument.Uri;
            position = location.Position;
        }
        else
        {
            await ErrorAsync(request.Id, ToolErrorCode.MethodNotFound, "Method not found").ConfigureAwait(false);
            return;
        }

        if (!_documents.TryGetValue(LanguageBindings.Key(uri), out var snapshot))
        {
            await ReplyAsync(request.Id, null).ConfigureAwait(false);
            return;
        }
        int offset = position is null ? 0 : snapshot.Lines.Offset(position);
        var span = range is null ? null : new TextRange(snapshot.Lines.Offset(range.Start), snapshot.Lines.Offset(range.End));
        var target = _bindings.Resolve(snapshot.Document);
        lock (_requests)
        {
            if (!_requests.ContainsKey(key))
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_connection.Token, snapshot.Changed.Token);
                _requests.Add(key, cancellation);
                // The reader must stay available for cancellation even when a tool works synchronously.
                _workers.Add(Task.Run(() => RespondAsync(request, key, target, offset, span, snapshot.Lines, cancellation)));
                return;
            }
        }
        await ErrorAsync(request.Id, ToolErrorCode.InvalidRequest, ErrorMessages.RequestIdInUse).ConfigureAwait(false);
    }

    private async Task RespondAsync(RpcRequest request, string key, (ILanguageTool Tool, LanguageDocument Document)? target,
        int offset, TextRange? span, DocumentLines lines, CancellationTokenSource cancellation)
    {
        byte[] response;
        try
        {
            var result = target is { } resolved
                ? await DispatchAsync(request.Method, resolved.Tool, resolved.Document, offset, span,
                    lines, cancellation.Token).ConfigureAwait(false) : null;
            cancellation.Token.ThrowIfCancellationRequested();
            response = Response(request.Id, result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            response = ToolSession.Failure(request.Id, ToolErrorCode.RequestCancelled, ErrorMessages.RequestCancelled);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Tool failures are local to this request. The next frame remains usable.
            response = ToolSession.Failure(request.Id, ToolErrorCode.InternalError, error.Message);
        }
        finally
        {
            lock (_requests)
            {
                _requests.Remove(key);
            }
            cancellation.Dispose();
        }
        try
        {
            await WriteAsync(response, _connection.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_connection.IsCancellationRequested)
        {
            // The peer left before the reply. An individual cancellation still gets a frame.
        }
    }

    private static async Task<JsonElement?> DispatchAsync(string method, ILanguageTool tool, LanguageDocument document,
        int offset, TextRange? span, DocumentLines lines, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (method is "textDocument/semanticTokens/full" or "textDocument/semanticTokens/range")
        {
            var tokens = await tool.ClassifyAsync(document, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(lines.Encode(tokens, span, cancellationToken), _json.LspTokens);
        }
        if (method == "textDocument/hover")
        {
            var hover = await tool.HoverAsync(document, offset, cancellationToken).ConfigureAwait(false);
            return hover is null ? null : JsonSerializer.SerializeToElement(
                new LspHover(new LspMarkup("markdown", hover.Markdown), lines.Range(hover.Range)), _json.LspHover);
        }

        var list = await tool.CompleteAsync(document, offset, cancellationToken).ConfigureAwait(false);
        var result = new LspCompletions(list.IsIncomplete, [.. list.Items.Select(item =>
            new LspItem(item.Label, item.Kind switch
            {
                LanguageCompletionKind.Function => 3,
                LanguageCompletionKind.Field => 5,
                LanguageCompletionKind.Type => 7,
                LanguageCompletionKind.Schema => 9,
                LanguageCompletionKind.Relation => 22,
                _ => 14
            }, item.Detail, item.InsertText))]);
        return JsonSerializer.SerializeToElement(result, _json.LspCompletions);
    }

    private async Task NotifyAsync(RpcRequest request)
    {
        if (!_initialized || _shutdown)
        {
            return;
        }
        switch (request.Method)
        {
            case "$/cancelRequest":
                var cancel = ToolRegistry.Read(request, IdeJsonContext.Default.CancelRequest);
                if (ToolSession.RequestKey(cancel.Id) is string key)
                {
                    lock (_requests)
                    {
                        _requests.GetValueOrDefault(key)?.Cancel();
                    }
                }
                break;
            case "textDocument/didOpen":
                Update(ToolRegistry.Read(request, _json.LspOpen).TextDocument);
                break;
            case "textDocument/didChange":
                var change = ToolRegistry.Read(request, _json.LspChange);
                if (_documents.TryGetValue(LanguageBindings.Key(change.TextDocument.Uri), out var previous)
                    && change.ContentChanges is [.., { } last])
                {
                    Update(previous.Document with { Version = change.TextDocument.Version, Text = last.Text });
                }
                break;
            case "textDocument/didClose":
                string uri = ToolRegistry.Read(request, _json.LspClose).TextDocument.Uri;
                Remove(LanguageBindings.Key(uri));
                await PublishAsync(new LspDiagnostics(uri, null, []), _connection.Token).ConfigureAwait(false);
                break;
            // initialized, didSave, client-specific and unknown notifications require no action.
        }
    }

    private void Remove(string key)
    {
        if (_documents.Remove(key, out var old))
        {
            old.Changed.Cancel();
            old.Changed.Dispose();
        }
    }

    private void Update(LspDocument document)
    {
        string key = LanguageBindings.Key(document.Uri);
        Remove(key);
        var snapshot = new Snapshot(document, new DocumentLines(document.Text), new CancellationTokenSource());
        _documents.Add(key, snapshot);
        _workers.Add(AnalyzeAsync(snapshot, snapshot.Changed.Token));
    }

    private async Task AnalyzeAsync(Snapshot snapshot, CancellationToken cancellationToken = default)
    {
        try
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            var document = snapshot.Document;
            var target = _bindings.Resolve(document);
            IReadOnlyList<LanguageDiagnostic> diagnostics = target is { } resolved
                ? await resolved.Tool.AnalyzeAsync(resolved.Document, cancellationToken).ConfigureAwait(false) : [];
            await PublishAsync(new LspDiagnostics(document.Uri, document.Version, [.. diagnostics.Select(item =>
                new LspDiagnostic(snapshot.Lines.Range(item.Range), item.Severity switch
                {
                    ToolMessageSeverity.Error => 1,
                    ToolMessageSeverity.Warning => 2,
                    _ => 3
                }, item.Text, item.Code, "Cohesion Language Server"))]), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _connection.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Analysis is triggered by a notification, so there is no id to reply to.
            Console.Error.WriteLine(error.Message);
        }
    }

    private async Task DrainAsync()
    {
        foreach (string key in _documents.Keys)
        {
            Remove(key);
        }
        await Task.WhenAll(_workers).ConfigureAwait(false);
        _workers.Clear();
    }

    private Task PublishAsync(LspDiagnostics diagnostics, CancellationToken cancellationToken = default)
    {
        var frame = new RpcRequest("2.0", "textDocument/publishDiagnostics",
            Params: JsonSerializer.SerializeToElement(diagnostics, _json.LspDiagnostics));
        return WriteAsync(JsonSerializer.SerializeToUtf8Bytes(frame, IdeJsonContext.Default.RpcRequest), cancellationToken);
    }

    private Task ErrorAsync(JsonElement? id, ToolErrorCode code, string message) =>
        WriteAsync(ToolSession.Failure(id, code, message), _connection.Token);

    private Task ReplyAsync(JsonElement id, JsonElement? result) => WriteAsync(Response(id, result), _connection.Token);

    private static byte[] Response(JsonElement id, JsonElement? result) =>
        JsonSerializer.SerializeToUtf8Bytes(new RpcResponse(id, result), IdeJsonContext.Default.RpcResponse);

    private async Task WriteAsync(byte[] body, CancellationToken cancellationToken = default)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Once a frame starts, only disconnect can interrupt the write.
            cancellationToken.ThrowIfCancellationRequested();
            await RpcFraming.WriteAsync(_output, body, _connection.Token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await _connection.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            _writer.Release();
        }
    }

    private sealed record Snapshot(LspDocument Document, DocumentLines Lines, CancellationTokenSource Changed);
}
