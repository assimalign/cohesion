using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Microsoft.VisualStudio.Extensibility.Shell;
using Microsoft.VisualStudio.Extensibility.Shell.FileDialog;
using Microsoft.VisualStudio.RpcContracts.OpenDocument;
using Microsoft.VisualStudio.Threading;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

// One singleton in this VS window's extension service provider. The two controls, VS
// commands and client events all dispatch model changes through the same sticky context.
internal sealed class ShellSession : IDisposable
{
    private readonly VisualStudioExtensibility _vs;
    private readonly TaskScheduler _scheduler;
    private readonly DocumentTargets _documents = new();
    private readonly HashSet<CancellationTokenSource> _operations = [];
    private readonly Lock _lifetime = new();
    private readonly CancellationTokenRegistration _shutdown;
    private HostClient? _client;
    private IDisposable? _subscription;
    private TaskCompletionSource? _connecting;
    private string? _languageEndpoint;
    private bool _disposed;

    public ShellSession(VisualStudioExtensibility extensibility, CancellationToken shutdown)
    {
        _vs = extensibility;
        using (Context.Apply())
        {
            _scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        }

        Tree = new TreeModel((request, token) => Client.GetChildrenAsync(request, token),
            InvokeActionAsync, RestartAsync, Cancel, RunAsync, (request, token) => Client.GetBranchAsync(request, token));
        Results = new ResultsViewModel((request, token) => Client.GetRowsAsync(request, token),
            (request, token) => Client.ClosePanelAsync(request, token), RunAsync);
        _documents.Changed += request => _ = _client?.NotifyDocumentAsync(request);
        _shutdown = shutdown.Register(Dispose);
    }

    internal NonConcurrentSynchronizationContext Context { get; } = new(sticky: true);

    internal TreeModel Tree { get; }

    internal ResultsViewModel Results { get; }

    private HostClient Client => _client ?? throw new IOException(ErrorMessages.HostDisconnected);

    internal event Action<bool>? LanguageAvailabilityChanged;

    internal void SetLanguageEndpoint(string? endpoint)
    {
        _languageEndpoint = endpoint;
        LanguageAvailabilityChanged?.Invoke(endpoint is not null);
    }

    internal async Task<string?> GetLanguageEndpointAsync(CancellationToken cancellationToken = default)
    {
        await ConnectAsync(cancellationToken);
        await _scheduler.SwitchTo();
        return _disposed || Tree.CanRestart ? null : _languageEndpoint;
    }

    internal async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _scheduler.SwitchTo();
        if (_connecting is { } startup)
        {
            await startup.Task.WaitAsync(cancellationToken);
        }
        else if (_client is null && !Tree.CanRestart)
        {
            await RestartAsync(cancellationToken);
        }
    }

    private async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        if (_connecting is not null || _disposed)
        {
            return;
        }

        _connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (_client is not null)
            {
                SetLanguageEndpoint(null);
            }
            Tree.CanRestart = false;
            Tree.Status = "Starting Cohesion…";
            Cancel();
            Results.Clear();
            _documents.Clear();
            await Tree.InitializeAsync([], cancellationToken);
            if (_client is { } previous)
            {
                await previous.DisposeAsync();
            }
            HostClient client;
            lock (_lifetime)
            {
                if (_disposed)
                {
                    return;
                }
                _client = client = HostClient.Start();
            }

            client.Disconnected += reason => Context.Post(_ =>
            {
                if (client == _client && !_disposed)
                {
                    Cancel();
                    SetLanguageEndpoint(null);
                    Tree.Status = reason;
                    Tree.CanRestart = true;
                }
            }, null);
            client.Progress += update => Context.Post(_ =>
            {
                if (client == _client && Tree.CanCancel)
                {
                    Tree.Total = update.Total ?? 0;
                    Tree.Progress = update.Completed;
                    Tree.Status = $"{update.Text} {update.Completed:N0}";
                }
            }, null);
            client.TreeChanged += change => _ = RefreshAsync(client, change);

            InitializeResult session = await client.InitializeAsync(cancellationToken);
            await Tree.InitializeAsync(session.Tools, cancellationToken);
            if (!Tree.CanRestart)
            {
                Tree.Status = string.Empty;
                SetLanguageEndpoint(session.LanguageServer);
            }
        }
        catch (Exception error) when (IsSessionError(error) || error is OperationCanceledException)
        {
            if (!Tree.CanRestart)
            {
                SetLanguageEndpoint(null);
                Tree.Status = error.Message;
                Tree.CanRestart = true;
            }
        }
        finally
        {
            _connecting.TrySetResult();
            _connecting = null;
        }
    }

    private async Task RefreshAsync(HostClient source, TreeChanged change, CancellationToken cancellationToken = default)
    {
        await _scheduler.SwitchTo();
        if (source != _client || _disposed || Tree.CanRestart)
        {
            return;
        }

        try
        {
            await Tree.RefreshAsync(change, cancellationToken);
        }
        catch (Exception error) when (IsSessionError(error) || error is OperationCanceledException)
        {
            if (source == _client && !Tree.CanRestart)
            {
                Tree.Status = error.Message;
            }
        }
    }

    private void Cancel()
    {
        foreach (var operation in new List<CancellationTokenSource>(_operations))
        {
            operation.Cancel();
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken = default)
    {
        if (_disposed || Tree.CanRestart || _connecting is not null)
        {
            return;
        }

        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _operations.Add(operation);
        Tree.Status = string.Empty;
        Tree.CanCancel = true;
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException)
        {
            if (!Tree.CanRestart && _connecting is null)
            {
                Tree.Status = "Cancelled.";
            }
        }
        catch (Exception error) when (IsSessionError(error))
        {
            if (!Tree.CanRestart)
            {
                Tree.Status = error.Message;
            }
        }
        finally
        {
            _operations.Remove(operation);
            Tree.CanCancel = _operations.Count != 0;
            if (!Tree.CanCancel)
            {
                Tree.Total = Tree.Progress = 0;
            }
        }
    }

    internal static bool IsSessionError(Exception error) => error is IOException or InvalidDataException
        or ToolException or JsonException or Win32Exception or UnauthorizedAccessException
        or InvalidOperationException or PlatformNotSupportedException or StreamJsonRpc.RemoteInvocationException;

    private async Task InvokeActionAsync(string toolId, ToolNodeId node, ToolAction action,
        CancellationToken cancellationToken = default)
    {
        if (action.InvokesCommand)
        {
            await InvokeAsync(new ToolCommand(toolId, action.Id, JsonElement.Parse("{}"), node), cancellationToken: cancellationToken);
            return;
        }

        var panel = await Client.OpenPanelAsync(new PanelOpen(toolId, node, action.Id), cancellationToken);
        await PresentAsync(panel, toolId, node, cancellationToken: cancellationToken);
    }

    private async Task InvokeAsync(ToolCommand command, bool waitForCancellationResult = false,
        CancellationToken cancellationToken = default)
    {
        HostClient client = Client;
        ToolCommandResult result = waitForCancellationResult
            ? await client.InvokeWithCancellationResultAsync(command, cancellationToken)
            : await client.InvokeAsync(command, cancellationToken);
        if (client != _client || _disposed || _connecting is not null || Tree.CanRestart)
        {
            return;
        }
        if (waitForCancellationResult && cancellationToken.IsCancellationRequested && result.Message is not null)
        {
            // A completed batch may report a partial count and refreshed rows after Cancel.
            cancellationToken = CancellationToken.None;
        }
        await ApplyCommandResultAsync(command, result, cancellationToken);
    }

    private async Task ShowFormAsync(FormView form, string panelId, string toolId, ToolNodeId? node,
        bool standalone, CancellationToken cancellationToken = default)
    {
        var submission = await FormControl.ShowAsync(this, _vs, form, panelId, toolId, node,
            Client.InvokeAsync, PickFileAsync, cancellationToken);
        // A mixed panel stays open. A command can also replace its originating panel in place.
        if (standalone && submission?.Result.Panel?.Id != panelId)
        {
            await Client.ClosePanelAsync(new PanelClose(panelId), cancellationToken);
        }
        if (submission is { } submitted)
        {
            await ApplyCommandResultAsync(submitted.Command, submitted.Result, cancellationToken);
        }
    }

    private async Task ApplyCommandResultAsync(ToolCommand command, ToolCommandResult result,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (result.ChangedNodes is { } changed)
        {
            foreach (var parent in changed)
            {
                await Tree.RefreshAsync(new TreeChanged(command.ToolId, parent), cancellationToken);
            }
        }
        if (result.Message is { } message)
        {
            Tree.Status = $"{message.Severity}: {message.Text}";
        }
        if (result.OpenDocument is { } document)
        {
            await OpenAsync(command.ToolId, document, cancellationToken);
        }
        if (result.Panel is { } panel)
        {
            await PresentAsync(panel, command.ToolId, command.NodeId, command, cancellationToken: cancellationToken);
        }
    }

    private async Task PresentAsync(ToolPanel panel, string toolId, ToolNodeId? node, ToolCommand? origin = null,
        (QueryTarget Target, string Text)? query = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (panel.Views is [FormView form])
        {
            await ShowFormAsync(form, panel.Id, toolId, node, standalone: true, cancellationToken);
            return;
        }

        bool display = false;
        foreach (var view in panel.Views)
        {
            switch (view)
            {
                case OpenDocumentView document:
                    await OpenAsync(toolId, document, cancellationToken);
                    break;
                case FileTransferView transfer:
                    await TransferAsync(transfer, Origin(transfer.CommandId), cancellationToken);
                    break;
                case ChoiceView choice:
                    await ChooseAsync(choice, Origin(choice.CommandId), cancellationToken);
                    break;
                default:
                    display = true;
                    break;
            }
        }
        if (display)
        {
            Results.Show(panel, (action, token) => ShowFormAsync(action, panel.Id, toolId, node, standalone: false, token),
                query?.Text, query?.Target is { } target ? async (range, token) =>
                {
                    if (_documents.FindDocument(target) is { } source)
                    {
                        await _vs.Documents().OpenTextDocumentAsync(source,
                            new OpenDocumentOptions(selection: range), token);
                    }
                } : null);
            await _vs.Shell().ShowToolWindowAsync<ResultsWindow>(activate: true, cancellationToken);
        }

        ToolCommand Origin(ToolActionId action) => origin
            ?? new ToolCommand(toolId, action, JsonElement.Parse("{}"), node, panel.Id);
    }

    private async Task TransferAsync(FileTransferView transfer, ToolCommand command, CancellationToken cancellationToken = default)
    {
        bool upload = transfer.Direction == FileTransferDirection.Upload;
        if (upload && transfer.Multiple)
        {
            var paths = await _vs.Shell().ShowOpenMultipleFilesDialogAsync(new FileDialogOptions(), cancellationToken);
            if (paths is { Count: > 0 })
            {
                var value = JsonSerializer.SerializeToElement([.. paths], IdeJsonContext.Default.StringArray);
                await InvokeAsync(WithArgument(command, transfer.CommandId, "paths", value),
                    waitForCancellationResult: true, cancellationToken);
            }
            return;
        }

        string? path = upload ? await PickFileAsync(cancellationToken) : await _vs.Shell().ShowSaveAsFileDialogAsync(
            new FileDialogOptions { InitialFileName = Path.GetFileName(transfer.SuggestedFileName) }, cancellationToken);
        if (!string.IsNullOrEmpty(path))
        {
            await InvokeAsync(WithPath(command, transfer.CommandId, path), cancellationToken: cancellationToken);
        }
    }

    private async Task ChooseAsync(ChoiceView view, ToolCommand command, CancellationToken cancellationToken = default)
    {
        const int cancel = -1;
        var choices = new ChoiceResultCollection<int>();
        for (int index = 0; index < view.Choices.Count; index++)
        {
            choices.Add(new ChoiceDescription(view.Choices[index].Label), index);
        }
        var options = new PromptOptions<int>(choices, defaultChoiceIndex: 0, dismissedReturns: cancel)
        {
            Icon = PromptOptions.WarningConfirm.Icon,
        };
        int selected = await _vs.Shell().ShowPromptAsync(view.Message, options.WithCancel(cancel, cancelIsDefault: true), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (selected != cancel)
        {
            var value = JsonSerializer.SerializeToElement(view.Choices[selected].Value, IdeJsonContext.Default.String);
            await InvokeAsync(WithArgument(command, view.CommandId, view.Field, value), waitForCancellationResult: true, cancellationToken);
        }
    }

    internal static ToolCommand WithPath(ToolCommand command, ToolActionId commandId, string path)
        => WithArgument(command, commandId, "path", JsonSerializer.SerializeToElement(path, IdeJsonContext.Default.String));

    private static ToolCommand WithArgument(ToolCommand command, ToolActionId commandId, string field, JsonElement value)
    {
        var fields = command.Arguments.Deserialize(IdeJsonContext.Default.IReadOnlyDictionaryStringJsonElement)!;
        var arguments = new Dictionary<string, JsonElement>(fields)
        {
            [field] = value
        };
        return command with
        {
            CommandId = commandId,
            Arguments = JsonSerializer.SerializeToElement(arguments, IdeJsonContext.Default.IReadOnlyDictionaryStringJsonElement)
        };
    }

    private async Task<string?> PickFileAsync(CancellationToken cancellationToken = default)
        => await _vs.Shell().ShowOpenFileDialogAsync(new FileDialogOptions(), cancellationToken);

    private async Task OpenAsync(string toolId, OpenDocumentView document, CancellationToken cancellationToken = default)
    {
        _subscription ??= await _vs.Documents().SubscribeAsync(_documents, filterRegex: null, cancellationToken);
        string path = _documents.NewPath(document.Language, Tree.GetLabel(toolId, document.TargetNodeId));
        await File.WriteAllTextAsync(path, document.InitialText, cancellationToken);
        var snapshot = await _vs.Documents().OpenTextDocumentAsync(new Uri(path), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        _documents.Remember(snapshot.Uri, toolId, document);
    }

    internal async Task<IReadOnlyList<LanguageToken>> ClassifyAsync(Uri uri, string text,
        CancellationToken cancellationToken = default)
    {
        await ConnectAsync(cancellationToken);
        await _scheduler.SwitchTo();
        var target = _documents.Find(uri);
        string? language = target?.Language ?? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".csql" => "sql",
            ".coql" => "oql",
            ".cgql" => "gql",
            ".chttp" => "http",
            _ => null
        };
        if (_disposed || Tree.CanRestart || language is null || _client is not { } client)
        {
            return [];
        }
        var result = await client.ClassifyAsync(new LanguageDocument(language, text, target?.Node), cancellationToken);
        return client == _client && target == _documents.Find(uri) ? result : [];
    }

    internal async Task RunQueryAsync(ITextViewSnapshot? view, CancellationToken cancellationToken = default)
    {
        await _scheduler.SwitchTo();
        if (view is null || _documents.Find(view.Document.Uri) is not { } target)
        {
            await _vs.Shell().ShowPromptAsync("Open a query from the Cohesion window to choose its target.",
                PromptOptions.OK, cancellationToken);
            return;
        }

        await RunAsync(async token =>
        {
            string text = string.Create(view.Document.Length, view.Document.Text, (span, range) => range.CopyTo(span));
            var request = target.CreateRequest(text, view.Selection.Start.Offset, view.Selection.End.Offset);
            var panel = await Client.ExecuteQueryAsync(request, token);
            await PresentAsync(panel, target.ToolId, target.Node, query: (target, text), cancellationToken: token);
        }, cancellationToken);
    }

    public void Dispose()
    {
        HostClient? client;
        lock (_lifetime)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            client = _client;
        }
        // The provider disposes synchronously. HostClient bounds shutdown and never resumes on the UI context.
        _shutdown.Unregister();
        _documents.Clear();
        if (client is not null)
        {
            using var context = JoinableTaskContext.CreateNoOpContext();
            context.Factory.Run(async () => await client.DisposeAsync());
        }
        _subscription?.Dispose();
        _documents.Dispose();
    }
}
