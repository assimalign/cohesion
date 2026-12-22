using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Ide.Database.Internal;

namespace Assimalign.Cohesion.Ide.Database;

/// <summary>
/// Presents local programs and manual Database connections with wire-backed query, key and blob workspaces.
/// </summary>
public sealed class DatabaseTool : ILanguageTool
{
    private static readonly ToolNode _root = new("connections", "Connections", "folder", true, "connections",
        [new("database.connection.add", "Add connection", "connection", true)]);

    private readonly Lock _gate = new();
    private readonly LocalDatabaseTree _local;
    private Dictionary<string, DatabaseWorkspace> _connections = new(StringComparer.Ordinal);
    private readonly Channel<ToolNodeId?> _changes = Channel.CreateUnbounded<ToolNodeId?>();
    private bool _disposed;

    /// <summary>
    /// Creates a tool that starts looking for local programs on the first tree request.
    /// </summary>
    public DatabaseTool() : this(DevelopmentDirectory.DefaultRoot, TimeSpan.FromSeconds(2))
    {
    }

    internal DatabaseTool(string? directory, TimeSpan scanInterval)
    {
        _local = new LocalDatabaseTree(directory, scanInterval, Languages, node => _changes.Writer.TryWrite(node));
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; } = new("cohesion.database", "Database", "database");

    /// <inheritdoc />
    public IReadOnlyList<QueryLanguage> Languages { get; } =
        [new("sql", "SQL", "Sql"), new("oql", "OQL", "Documents"), new("gql", "GQL", "Graph")];

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The tool has been disposed.</exception>
    public void Configure(JsonElement settings)
    {
        if (settings.ValueKind == JsonValueKind.Undefined)
        {
            return;
        }

        if (settings.ValueKind != JsonValueKind.Object)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.SettingsInvalid);
        }

        if (!settings.TryGetProperty("connections", out JsonElement saved))
        {
            return;
        }

        if (saved.ValueKind != JsonValueKind.Array)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.SettingsInvalid);
        }

        // Publish only a complete batch. A refused initialize may be retried.
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var pending = new Dictionary<string, DatabaseWorkspace>(_connections, StringComparer.Ordinal);
            foreach (JsonElement item in saved.EnumerateArray())
            {
                Add(pending, new CommandArguments(item));
            }

            _connections = pending;
        }
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The tool has been disposed.</exception>
    public async ValueTask<IReadOnlyList<ToolNode>> GetChildrenAsync(ToolNodeId? parent, CancellationToken cancellationToken = default)
        => (await GetBranchAsync(parent, cancellationToken).ConfigureAwait(false)).Children;

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The tool has been disposed.</exception>
    public async ValueTask<TreeBranch> GetBranchAsync(ToolNodeId? parent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (parent == _root.Id)
            {
                return new([.. _connections.Values.Select(item => item.Parent)]);
            }
        }

        if (parent is null)
        {
            await _local.ScanAsync(startPolling: true, cancellationToken).ConfigureAwait(false);
            return new([LocalDatabaseTree.Root, _root]);
        }

        if (_local.Children(parent.Value) is { } children)
        {
            return new(children);
        }

        DatabaseWorkspace workspace = Find(parent.Value);
        return await workspace.RunAsync(() => workspace.GetBranchAsync(parent.Value, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The tool has been disposed.</exception>
    public async ValueTask<ToolPanel> OpenPanelAsync(ToolNodeId node, ToolActionId action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (action == default || node == _root.Id && action.Value != "database.connection.add")
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
        }

        if (node == _root.Id)
        {
            var form = new FormView("connection", "Add connection",
                [
                    new("name", "Name", FormFieldKind.Text, true),
                    new("endpoint", "Endpoint", FormFieldKind.Text, true, $"localhost:{DatabaseConnectionSettings.DefaultPort}"),
                    new("model", "Model", FormFieldKind.Choice, true, "Sql", ["Sql", "Documents", "Graph", "KeyValue", "Blob"]),
                    new("database", "Database", FormFieldKind.Text, true),
                    new("principal", "Principal", FormFieldKind.Text, false, "anonymous"),
                ], action, "Add");
            return new ToolPanel(Guid.NewGuid().ToString("N"), form.Title, [form]);
        }

        DatabaseWorkspace workspace = Find(node);
        var panel = await workspace.RunAsync(() => workspace.OpenPanelAsync(node, action, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return panel with { ModelIcon = workspace.ModelIcon };
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">The command is null.</exception>
    /// <exception cref="ObjectDisposedException">The tool has been disposed.</exception>
    public async ValueTask<ToolCommandResult> InvokeAsync(ToolCommand command, IProgress<ToolProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        if (command.ToolId != Descriptor.Id || command.CommandId == default)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
        }

        var fields = new CommandArguments(command.Arguments);
        if (command.CommandId.Value == "database.local.refresh" && command.NodeId == LocalDatabaseTree.Root.Id)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
            }

            await _local.ScanAsync(startPolling: false, cancellationToken).ConfigureAwait(false);
            return new ToolCommandResult(ChangedNodes: [LocalDatabaseTree.Root.Id]);
        }

        if (command.CommandId.Value == "database.connection.add" && (command.NodeId is null || command.NodeId == _root.Id))
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Add(_connections, fields, validateName: true);
            }

            return new ToolCommandResult(ChangedNodes: [_root.Id]);
        }

        ToolNodeId node = command.NodeId ?? throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.NodeUnknown);
        if (command.CommandId.Value == "database.connection.remove")
        {
            DatabaseWorkspace? removed;
            lock (_gate)
            {
                if (node == default || !_connections.Remove(node.Value, out removed))
                {
                    throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
                }
            }

            await removed.DisposeAsync().ConfigureAwait(false);
            return new ToolCommandResult(ChangedNodes: [_root.Id]);
        }

        DatabaseWorkspace workspace = Find(node);
        var result = await workspace.RunAsync(() => workspace.InvokeAsync(node, command, fields, progress, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return result.Panel is null ? result : result with { Panel = result.Panel with { ModelIcon = workspace.ModelIcon } };
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">The request or its text is null.</exception>
    /// <exception cref="ObjectDisposedException">The tool has been disposed.</exception>
    public async ValueTask<ToolPanel> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Text);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.TargetNodeId == _root.Id || request.TargetNodeId == LocalDatabaseTree.Root.Id)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.QueryTargetInvalid);
        }

        DatabaseWorkspace workspace = Find(request.TargetNodeId);
        var panel = await workspace.RunAsync(() => workspace.ExecuteAsync(request, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        return panel with { ModelIcon = workspace.ModelIcon };
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LanguageToken>> ClassifyAsync(LanguageDocument document,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(QueryClassifier.Classify(document, Target(document)?.CachedNames(document.Language),
            cancellationToken));

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LanguageDiagnostic>> AnalyzeAsync(LanguageDocument document,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(QueryLanguageService.Analyze(document, cancellationToken));

    /// <inheritdoc />
    public ValueTask<LanguageCompletionList> CompleteAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default)
        => QueryLanguageService.CompleteAsync(document, offset, Target(document), cancellationToken);

    /// <inheritdoc />
    public ValueTask<LanguageHover?> HoverAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default)
        => QueryLanguageService.HoverAsync(document, offset, Target(document), cancellationToken);

    private DatabaseWorkspace? Target(LanguageDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.TargetNodeId is not { } id)
        {
            return null;
        }
        var workspace = TryFind(id);
        return workspace?.Database.Id == id ? workspace : null;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ToolNodeId?> WatchChangesAsync(CancellationToken cancellationToken = default)
        => _changes.Reader.ReadAllAsync(cancellationToken);

    /// <summary>
    /// Stops local scans, completes the change stream and closes all remaining rentals and clients.
    /// </summary>
    /// <returns>The completion of all connection teardowns.</returns>
    public async ValueTask DisposeAsync()
    {
        DatabaseWorkspace[] connections;
        lock (_gate)
        {
            _disposed = true;
            connections = [.. _connections.Values];
            _connections.Clear();
        }

        _changes.Writer.TryComplete();
        await Task.WhenAll(connections.Select(item => item.DisposeAsync().AsTask()).Append(_local.DisposeAsync().AsTask()))
            .ConfigureAwait(false);
    }

    private void Add(Dictionary<string, DatabaseWorkspace> connections, CommandArguments fields, bool validateName = false)
    {
        string name = fields.Required("name").Trim();
        var session = new WireSession(fields);
        if (validateName && session.NameRefusal is { } refusal)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, refusal);
        }
        var connection = new ToolNode($"connection:{Uri.EscapeDataString(name)}", name, DatabaseModelIcons.GetIcon(session.Model), true, "connection",
            [new("database.connection.remove", "Remove connection", "connection", InvokesCommand: true)], session.Model.ToString());
        // Reusing a connection name with another endpoint or principal must not rebind old documents.
        var workspace = new DatabaseWorkspace(connection, $"{connection.Id}/{session.TargetId}", session,
            Languages, node => _changes.Writer.TryWrite(node));
        if (!connections.TryAdd(connection.Id.Value, workspace))
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ConnectionExists);
        }
    }

    private DatabaseWorkspace Find(ToolNodeId node)
        => TryFind(node) ?? throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);

    private DatabaseWorkspace? TryFind(ToolNodeId node)
    {
        if (node != default)
        {
            int separator = node.Value.IndexOf('/');
            string key = separator < 0 ? node.Value : node.Value[..separator];
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if ((_connections.GetValueOrDefault(key) ?? _local.Find(key)) is { } workspace)
                {
                    return workspace;
                }
            }
        }

        return null;
    }
}
