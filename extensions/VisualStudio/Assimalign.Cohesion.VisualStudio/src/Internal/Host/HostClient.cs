using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

using ReentrantSemaphore = Microsoft.VisualStudio.Threading.ReentrantSemaphore;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

// One connection per host process. A restart gets a new client, including a fresh request id space.
internal sealed class HostClient : IAsyncDisposable
{
    private static readonly IdeJsonContext _json = IdeJsonContext.Default;
    private readonly Process? _process;
    private readonly Stream _output;
    private readonly string? _settingsPath;
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly ReentrantSemaphore _write = ReentrantSemaphore.Create(1,
        joinableTaskContext: null, ReentrantSemaphore.ReentrancyMode.NotRecognized);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;
    private readonly Task<string> _diagnostics;
    private long _nextId;
    private bool _stopping;
    private string? _disconnectReason;

    internal HostClient(Stream input, Stream output, string? settingsPath = null, Process? process = null,
        TextReader? errors = null)
    {
        _output = output;
        _settingsPath = settingsPath;
        _process = process;
        _diagnostics = ReadErrorsAsync(errors ?? TextReader.Null, _lifetime.Token);
        _reader = Task.Run(() => ReceiveAsync(input, _lifetime.Token));
    }

    internal event Action<TreeChanged>? TreeChanged;
    internal event Action<ProgressNotification>? Progress;
    internal event Action<string>? Disconnected;

    internal int? ExitCode { get; private set; }

    internal static string ExecutablePath
    {
        get
        {
            string rid = RuntimeInformation.OSArchitecture switch
            {
                Architecture.Arm64 => "win-arm64",
                Architecture.X64 => "win-x64",
                _ => throw new PlatformNotSupportedException(ErrorMessages.UnsupportedArchitecture)
            };
            // AppContext.BaseDirectory belongs to the VS extension host, not the installed VSIX.
            return Path.Combine(Path.GetDirectoryName(typeof(HostClient).Assembly.Location)!,
                "host", rid, "Assimalign.Cohesion.Ide.Host.exe");
        }
    }

    internal static HostClient Start(string? executable = null, string? settingsPath = null)
    {
        settingsPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cohesion", "ide-settings.json");
        Process process = Process.Start(new ProcessStartInfo(executable ?? ExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new IOException(ErrorMessages.HostStartFailed);

        return new HostClient(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, settingsPath,
            process, process.StandardError);
    }

    private static async Task<string> ReadErrorsAsync(TextReader errors, CancellationToken cancellationToken = default)
    {
        const int capacity = 50;
        var lines = new Queue<string>(capacity);
        using (errors)
        {
            try
            {
                while (await errors.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    if (lines.Count == capacity)
                    {
                        lines.Dequeue();
                    }
                    lines.Enqueue(line);
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Preserve complete lines even if the diagnostic pipe broke during shutdown.
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal async Task<InitializeResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyDictionary<string, JsonElement>? settings = null;
        if (_settingsPath is not null && File.Exists(_settingsPath))
        {
            await using FileStream file = File.OpenRead(_settingsPath);
            settings = await JsonSerializer.DeserializeAsync(file, _json.IReadOnlyDictionaryStringJsonElement,
                cancellationToken).ConfigureAwait(false) ?? throw new JsonException(ErrorMessages.InvalidSettings);
        }

        string version = typeof(HostClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+', 2)[0];
        var request = new InitializeRequest(RpcRequest.ContractVersion, "Visual Studio", version, settings);
        InitializeResult result = await CallAsync("cohesion/initialize", request, _json.InitializeRequest,
            _json.InitializeResult, cancellationToken).ConfigureAwait(false);
        if (result.ContractVersion != RpcRequest.ContractVersion)
        {
            throw ToolException.Create(ToolErrorCode.ContractVersionMismatch, ErrorMessages.ContractVersionMismatch);
        }
        return result;
    }

    internal Task<IReadOnlyList<ToolNode>> GetChildrenAsync(TreeChildren request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/tree/children", request, _json.TreeChildren, _json.ToolNodeList, cancellationToken);

    internal Task<TreeBranch> GetBranchAsync(TreeChildren request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/tree/branch", request, _json.TreeChildren, _json.TreeBranch, cancellationToken);

    internal Task<ToolPanel> OpenPanelAsync(PanelOpen request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/panel/open", request, _json.PanelOpen, _json.ToolPanel, cancellationToken);

    internal Task<ToolCommandResult> InvokeAsync(ToolCommand request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/command/invoke", request, _json.ToolCommand, _json.ToolCommandResult, cancellationToken);

    internal Task<ToolCommandResult> InvokeWithCancellationResultAsync(ToolCommand request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/command/invoke", request, _json.ToolCommand, _json.ToolCommandResult, cancellationToken,
            waitForCancellationResult: true);

    internal Task<IReadOnlyList<LanguageToken>> ClassifyAsync(LanguageDocument document, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/language/classify", document, _json.LanguageDocument, _json.LanguageTokenList, cancellationToken);

    internal Task<ToolPanel> ExecuteQueryAsync(QueryRequest request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/query/execute", request, _json.QueryRequest, _json.ToolPanel, cancellationToken);

    internal Task<RowPage> GetRowsAsync(PanelRows request, CancellationToken cancellationToken = default) =>
        CallAsync("cohesion/panel/rows", request, _json.PanelRows, _json.RowPage, cancellationToken);

    internal Task ClosePanelAsync(PanelClose request, CancellationToken cancellationToken = default) =>
        SendAsync(new RpcRequest("2.0", "cohesion/panel/close",
            Params: JsonSerializer.SerializeToElement(request, _json.PanelClose)), cancellationToken);

    internal async Task NotifyDocumentAsync(RpcRequest notification, CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync(notification, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A disconnect has its own session notification. Never replay a binding to the next host.
        }
    }

    private async Task<TResult> CallAsync<TRequest, TResult>(string method, TRequest request,
        JsonTypeInfo<TRequest> input, JsonTypeInfo<TResult> output, CancellationToken cancellationToken = default,
        bool waitForCancellationResult = false)
        where TResult : class
    {
        JsonElement result = await RequestAsync(method, JsonSerializer.SerializeToElement(request, input),
            cancellationToken, waitForCancellationResult).ConfigureAwait(false);
        return result.Deserialize(output) ?? throw new InvalidDataException(ErrorMessages.HostResponseInvalid);
    }

    private async Task<JsonElement> RequestAsync(string method, JsonElement parameters,
        CancellationToken cancellationToken = default, bool waitForCancellationResult = false)
    {
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id;
        lock (_pending)
        {
            ObjectDisposedException.ThrowIf(_stopping && method != "cohesion/shutdown", this);
            if (_disconnectReason is { } reason)
            {
                throw new IOException(reason);
            }
            id = ++_nextId;
            _pending.Add(id, completion);
        }

        try
        {
            var request = new RpcRequest("2.0", method, JsonSerializer.SerializeToElement(id, _json.Int64), parameters);
            await SendAsync(request, cancellationToken).ConfigureAwait(false);
            JsonElement reply;
            try
            {
                reply = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (method != "cohesion/shutdown")
            {
                // The request frame has been written. Cancel its id without interrupting other frames.
                var cancel = new CancelRequest(request.Id);
                await SendAsync(new RpcRequest("2.0", "$/cancelRequest",
                    Params: JsonSerializer.SerializeToElement(cancel, _json.CancelRequest))).ConfigureAwait(false);
                if (!waitForCancellationResult)
                {
                    throw;
                }
                reply = await completion.Task.ConfigureAwait(false);
            }

            if (reply.ValueKind == JsonValueKind.Undefined)
            {
                throw new IOException(_disconnectReason);
            }
            if (reply.TryGetProperty("error", out JsonElement failure))
            {
                RpcError error = failure.Deserialize(_json.RpcError) ?? throw new InvalidDataException(ErrorMessages.HostResponseInvalid);
                if (error.Code == (int)ToolErrorCode.RequestCancelled)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                throw ToolException.Create((ToolErrorCode)error.Code, error.Message);
            }
            return reply.TryGetProperty("result", out JsonElement result) ? result :
                throw new InvalidDataException(ErrorMessages.HostResponseInvalid);
        }
        finally
        {
            lock (_pending)
            {
                _pending.Remove(id);
            }
        }
    }

    private async Task SendAsync(RpcRequest request, CancellationToken cancellationToken = default)
    {
        byte[] frame = JsonSerializer.SerializeToUtf8Bytes(request, _json.RpcRequest);
        try
        {
            // Cancelling a caller partway through a frame would corrupt every following request.
            await _write.ExecuteAsync(() => RpcFraming.WriteAsync(_output, frame, _lifetime.Token).AsTask(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception)
        {
            await DisconnectAsync(exception.Message).ConfigureAwait(false);
            throw;
        }
    }

    private async Task ReceiveAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        using var input = new BufferedStream(stream);
        string reason = ErrorMessages.HostDisconnected;
        try
        {
            while (await RpcFraming.ReadAsync(input, cancellationToken).ConfigureAwait(false) is { } body)
            {
                JsonElement message = JsonElement.Parse(body);
                if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("jsonrpc", out JsonElement version)
                    || !version.ValueEquals("2.0"))
                {
                    throw new InvalidDataException(ErrorMessages.HostResponseInvalid);
                }
                if (message.TryGetProperty("method", out JsonElement method))
                {
                    switch (method.GetString())
                    {
                        case "cohesion/tree/changed":
                            TreeChanged?.Invoke(message.GetProperty("params").Deserialize(_json.TreeChanged)
                                ?? throw new InvalidDataException(ErrorMessages.HostResponseInvalid));
                            break;
                        case "cohesion/progress":
                            Progress?.Invoke(message.GetProperty("params").Deserialize(_json.ProgressNotification)
                                ?? throw new InvalidDataException(ErrorMessages.HostResponseInvalid));
                            break;
                    }
                    continue;
                }
                if (!message.TryGetProperty("id", out JsonElement id) || !id.TryGetInt64(out long key))
                {
                    throw new InvalidDataException(ErrorMessages.HostResponseInvalid);
                }
                lock (_pending)
                {
                    // A late response after local cancellation has no remaining waiter.
                    _pending.GetValueOrDefault(key)?.TrySetResult(message);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
            or DecoderFallbackException or InvalidOperationException or KeyNotFoundException)
        {
            reason = exception.Message;
        }
        finally
        {
            await DisconnectAsync(reason).ConfigureAwait(false);
        }
    }

    private async Task DisconnectAsync(string reason)
    {
        lock (_pending)
        {
            if (_disconnectReason is not null)
            {
                return;
            }
            _disconnectReason = reason;
        }

        try
        {
            // stdout can reach EOF before the last stderr read completes. Bound the wait
            // for a broken protocol where the peer is still alive and holding stderr open.
            string diagnostics = await _diagnostics.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            if (diagnostics.Length != 0)
            {
                reason += Environment.NewLine + diagnostics;
            }
        }
        catch (TimeoutException)
        {
            // Restart remains available even when the peer stops responding.
        }

        lock (_pending)
        {
            _disconnectReason = reason;
            foreach (TaskCompletionSource<JsonElement> pending in _pending.Values)
            {
                pending.TrySetResult(default);
            }
            if (_stopping)
            {
                return;
            }
        }
        Disconnected?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_pending)
        {
            if (_stopping)
            {
                return;
            }
            _stopping = true;
        }

        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            // The deadline also bounds a blocked pipe write when the host has stopped reading.
            await ShutdownAsync(grace.Token).WaitAsync(grace.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ToolException or OperationCanceledException
            or InvalidDataException or ObjectDisposedException or JsonException)
        {
            // A crashed or unresponsive peer cannot finish the handshake.
        }
        finally
        {
            if (_process is { HasExited: false })
            {
                try
                {
                    _process.Kill();
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
                {
                    // The process may have exited between the check and the kill.
                }
            }
            await _lifetime.CancelAsync().ConfigureAwait(false);
            await DisconnectAsync(ErrorMessages.HostDisconnected).ConfigureAwait(false);
            _output.Dispose();
            _write.Dispose();
            _process?.Dispose();
            _lifetime.Dispose();
        }
    }

    private async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RequestAsync("cohesion/shutdown", default, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolException exception) when (exception.Code == ToolErrorCode.NotInitialized)
        {
            // The host still accepts exit after a refused initialization.
        }
        await SendAsync(new RpcRequest("2.0", "cohesion/exit"), cancellationToken).ConfigureAwait(false);
        if (_process is not null)
        {
            await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            ExitCode = _process.ExitCode;
        }
        await _reader.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
