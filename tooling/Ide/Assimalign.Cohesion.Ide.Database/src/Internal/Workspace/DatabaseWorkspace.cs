using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Each connection owns its mutable catalog and exactly one serial wire session.
internal sealed class DatabaseWorkspace : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WireSession _session;
    private readonly Action<ToolNodeId> _catalogChanged;
    private readonly QueryLanguage? _language;
    private readonly ToolNode _database;
    private readonly Dictionary<ToolNodeId, ToolNode[]> _schemas = [];
    private readonly Dictionary<ToolNodeId, (string Schema, string Type)> _folders = [];
    private readonly Dictionary<ToolNodeId, string> _previews = [];
    private readonly Dictionary<ToolNodeId, ToolNode> _containers = [];
    private bool _disposed;

    public DatabaseWorkspace(ToolNode parent, ToolNodeId id, WireSession session,
        IReadOnlyList<QueryLanguage> languages, Action<ToolNodeId> catalogChanged)
    {
        Parent = parent;
        _session = session;
        _catalogChanged = catalogChanged;
        _language = languages.SingleOrDefault(item => item.Model == _session.Model.ToString());

        ToolAction action = _session.Model switch
        {
            DatabaseModel.Blob => new("database.container.open", "Open a container by name", "container", true),
            DatabaseModel.KeyValue => new("database.key.browse", "Browse keys", "key", true),
            _ => new("database.query.new", $"New {_language!.Title} query", "database", true, InvokesCommand: true),
        };
        bool expandable = _session.Model is DatabaseModel.Sql or DatabaseModel.Documents or DatabaseModel.Blob;
        _database = new ToolNode(id, _session.Database, "database", expandable, "database", [action]);
    }

    public ToolNode Parent { get; }

    public ToolNode Database => _database;

    public bool Matches(DatabaseModel model, DnsEndPoint endpoint)
        => _session.Model == model && _session.EndPoint.Equals(endpoint);

    public async ValueTask<T> RunAsync<T>(Func<ValueTask<T>> operation, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
            }

            return await operation().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<IReadOnlyList<ToolNode>> GetChildrenAsync(ToolNodeId node, CancellationToken cancellationToken = default)
    {
        try
        {
            if (node == Parent.Id)
            {
                return [_database];
            }

            if (node == _database.Id)
            {
                return _session.Model switch
                {
                    DatabaseModel.Sql => await GetSchemasAsync(cancellationToken).ConfigureAwait(false),
                    DatabaseModel.Documents => await GetCollectionsAsync(cancellationToken).ConfigureAwait(false),
                    DatabaseModel.Blob => [.. _containers.Values],
                    _ => [],
                };
            }

            if (_schemas.TryGetValue(node, out ToolNode[]? folders))
            {
                return folders;
            }

            if (_folders.TryGetValue(node, out var folder))
            {
                return await GetRelationsAsync(node, folder.Schema, folder.Type, cancellationToken).ConfigureAwait(false);
            }

            if (_previews.ContainsKey(node) || _containers.ContainsKey(node))
            {
                return [];
            }

            throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
        }
        catch (Exception exception) when (WireSession.IsFailure(exception))
        {
            return [new ToolNode($"{node}/error", "Catalog unavailable", "lock", false, "error", [], WireSession.Describe(exception))];
        }
    }

    public async ValueTask<ToolPanel> OpenPanelAsync(ToolNodeId node, ToolActionId action, CancellationToken cancellationToken = default)
    {
        string id = Guid.NewGuid().ToString("N");
        try
        {
            switch (action.Value)
            {
                case "database.query.select" when _previews.TryGetValue(node, out string? query):
                    return await ExecuteAsync(new QueryRequest(_language!.Id, query, _database.Id), cancellationToken).ConfigureAwait(false);
                case "database.container.open" when node == _database.Id && _session.Model == DatabaseModel.Blob:
                    return new ToolPanel(id, "Open a container by name",
                        [new FormView("container", "Open a container by name",
                            [new("name", "Container name", FormFieldKind.Text, true)], action, "Open")]);
                case "database.key.browse" when node == _database.Id && _session.Model == DatabaseModel.KeyValue:
                    return await KeyBrowser.ScanAsync(_session, id, cancellationToken: cancellationToken).ConfigureAwait(false);
                case "database.blob.browse" when _containers.TryGetValue(node, out ToolNode? container):
                    return await BlobBrowser.ListAsync(_session, container.Label, id, cancellationToken: cancellationToken).ConfigureAwait(false);
                default:
                    ValidateNode(node);
                    throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
            }
        }
        catch (Exception exception) when (WireSession.IsFailure(exception))
        {
            return new ToolPanel(id, _session.Database,
                [new MessagesView([new(ToolMessageSeverity.Error, WireSession.Describe(exception))])]);
        }
    }

    public async ValueTask<ToolCommandResult> InvokeAsync(ToolNodeId node, ToolCommand command, CommandArguments fields,
        IProgress<ToolProgress>? progress, CancellationToken cancellationToken = default)
    {
        try
        {
            if (node == _database.Id)
            {
                if (command.CommandId.Value == "database.query.new" && _language is not null)
                {
                    return new ToolCommandResult(OpenDocument: new OpenDocumentView(_language.Id, node));
                }

                if (command.CommandId.Value == "database.container.open" && _session.Model == DatabaseModel.Blob)
                {
                    string name = fields.Required("name");
                    ToolNodeId id = $"{node}/containers/{Uri.EscapeDataString(name)}";
                    _containers[id] = new ToolNode(id, name, "container", false, "container",
                        [new("database.blob.browse", "Browse blobs", "blob", true)]);
                    return new ToolCommandResult(ChangedNodes: [node]);
                }

                if (_session.Model == DatabaseModel.KeyValue)
                {
                    return await KeyBrowser.InvokeAsync(_session, command, fields, cancellationToken).ConfigureAwait(false);
                }
            }

            if (_containers.TryGetValue(node, out ToolNode? container))
            {
                return await BlobBrowser.InvokeAsync(_session, container.Label, command, fields, progress, cancellationToken)
                    .ConfigureAwait(false);
            }

            ValidateNode(node);
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
        }
        catch (Exception exception) when (WireSession.IsFailure(exception) || exception is IOException or UnauthorizedAccessException)
        {
            return new ToolCommandResult(Message: new ToolMessage(ToolMessageSeverity.Error, WireSession.Describe(exception)));
        }
    }

    public ValueTask<ToolPanel> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ValidateNode(request.TargetNodeId);
        if (request.TargetNodeId != _database.Id || _language is null || request.Language != _language.Id)
        {
            return ValueTask.FromResult(new ToolPanel(Guid.NewGuid().ToString("N"), _session.Database,
                [new MessagesView([new(ToolMessageSeverity.Error, ErrorMessages.QueryTargetInvalid)])]));
        }

        return QueryRunner.ExecuteAsync(_session, request, () => _catalogChanged(_database.Id), cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await _session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // A request may already hold a reference obtained before removal. Let it
            // acquire the gate and observe _disposed instead of invalidating its wait.
            _gate.Release();
        }
    }

    private void ValidateNode(ToolNodeId node)
    {
        if (node != Parent.Id && node != _database.Id && !_previews.ContainsKey(node)
            && !_containers.ContainsKey(node) && !_schemas.ContainsKey(node) && !_folders.ContainsKey(node))
        {
            throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
        }
    }

    private async ValueTask<IReadOnlyList<ToolNode>> GetSchemasAsync(CancellationToken cancellationToken = default)
    {
        const string catalog = "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA ORDER BY SCHEMA_NAME;";
        SqlConnection connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
        SqlResultSet schemas = await connection.QueryAsync(catalog, cancellationToken: cancellationToken).ConfigureAwait(false);
        _schemas.Clear();
        _folders.Clear();
        _previews.Clear();
        var children = new List<ToolNode>();
        foreach (SqlRow row in schemas)
        {
            string schema = row.GetString(0);
            if (schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)
                || schema.Equals("COHESION_SCHEMA", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ToolNodeId id = $"{_database.Id}/schema/{Uri.EscapeDataString(schema)}";
            var tables = new ToolNode($"{id}/tables", "Tables", "folder", true, "tables", []);
            var views = new ToolNode($"{id}/views", "Views", "folder", true, "views", []);
            _schemas[id] = [tables, views];
            _folders[tables.Id] = (schema, "BASE TABLE");
            _folders[views.Id] = (schema, "VIEW");
            children.Add(new ToolNode(id, schema, "folder", true, "schema", []));
        }

        return children;
    }

    private async ValueTask<IReadOnlyList<ToolNode>> GetRelationsAsync(ToolNodeId folder, string schema, string type,
        CancellationToken cancellationToken = default)
    {
        const string catalog = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES "
            + "WHERE TABLE_SCHEMA = @schema AND TABLE_TYPE = @type ORDER BY TABLE_NAME;";
        var parameters = new Dictionary<string, object?> { ["schema"] = schema, ["type"] = type };
        SqlConnection connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
        SqlResultSet relations = await connection.QueryAsync(catalog, parameters, cancellationToken).ConfigureAwait(false);

        // Refresh only this folder. Objects in other expanded folders keep their preview actions.
        string prefix = $"{folder}/";
        foreach (ToolNodeId previous in _previews.Keys.Where(key => key.Value.StartsWith(prefix, StringComparison.Ordinal)))
        {
            _previews.Remove(previous);
        }

        string kind = type == "VIEW" ? "view" : "table";
        var children = new List<ToolNode>();
        foreach (SqlRow row in relations)
        {
            string name = row.GetString(0);
            ToolNodeId id = prefix + Uri.EscapeDataString(name);
            _previews[id] = $"SELECT * FROM {Quote(schema)}.{Quote(name)} LIMIT 100;";
            children.Add(new ToolNode(id, name, kind, false, kind,
                [new("database.query.select", "Select first 100 rows", kind, true)]));
        }

        return children;
    }

    private async ValueTask<IReadOnlyList<ToolNode>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        DocumentConnection connection = await _session.ConnectAsync<DocumentConnection>(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> collections = await connection.GetCollectionsAsync(cancellationToken).ConfigureAwait(false);
        _previews.Clear();
        var children = new List<ToolNode>();
        foreach (string name in collections)
        {
            ToolNodeId id = $"{_database.Id}/collections/{Uri.EscapeDataString(name)}";
            _previews[id] = $"SELECT * FROM {Quote(name)} LIMIT 100;";
            children.Add(new ToolNode(id, name, "collection", false, "collection",
                [new("database.query.select", "Select first 100 documents", "collection", true)]));
        }

        return children;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
