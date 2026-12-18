using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Each connection owns its mutable catalog and exactly one serial wire session.
internal sealed partial class DatabaseWorkspace : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly WireSession _session;
    private readonly Action<ToolNodeId> _catalogChanged;
    private readonly QueryLanguage? _language;
    private readonly ToolNode _database;
    private readonly ToolNode _systemFolder;
    private readonly DatabaseCatalogCache _catalog;
    private readonly BlobBrowser _blobs = new();
    private readonly Dictionary<ToolNodeId, IReadOnlyList<ToolNode>> _catalogChildren = [];
    private readonly Dictionary<ToolNodeId, SqlObjectName> _tables = [];
    private readonly Dictionary<ToolNodeId, SqlObjectName> _views = [];
    private readonly Dictionary<ToolNodeId, QueryPreview> _previews = [];
    private bool _disposed;

    private enum PreviewMode { Results, QueryAndResults, QueryOnly }

    private sealed record QueryPreview(ToolActionId Action, string Text, PreviewMode Mode = PreviewMode.Results);

    public DatabaseWorkspace(ToolNode parent, ToolNodeId id, WireSession session,
        IReadOnlyList<QueryLanguage> languages, Action<ToolNodeId> catalogChanged)
    {
        Parent = parent;
        _session = session;
        _catalog = new DatabaseCatalogCache(session);
        _catalogChanged = catalogChanged;
        _language = languages.SingleOrDefault(item => item.Model == _session.Model.ToString());

        ToolAction action = _session.Model switch
        {
            DatabaseModel.Blob => new("database.container.open", "Open a container by name", "container", true),
            DatabaseModel.KeyValue => new("database.key.browse", "Browse keys", "key", true),
            _ => new("database.query.new", $"New {_language!.Title} query", "database", true, InvokesCommand: true),
        };
        _database = new ToolNode(id, _session.Database, "database", true, "database", [action],
            ReloadOnExpand: _session.Model == DatabaseModel.Blob);
        _systemFolder = new ToolNode($"{id}/system", "System", "folder", true, "folder", []);
    }

    public ToolNode Parent { get; }

    public ToolNode Database => _database;

    public string ModelIcon => DatabaseModelIcons.GetIcon(_session.Model);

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

    public async ValueTask<TreeBranch> GetBranchAsync(ToolNodeId node, CancellationToken cancellationToken = default)
    {
        try
        {
            if (node == Parent.Id)
            {
                return new([_database]);
            }

            if (node == _database.Id)
            {
                ClearCatalog();
                IReadOnlyList<ToolNode> databaseChildren = _session.Model switch
                {
                    DatabaseModel.Sql => await GetSqlChildrenAsync(cancellationToken).ConfigureAwait(false),
                    DatabaseModel.Graph => await GetGraphChildrenAsync(cancellationToken).ConfigureAwait(false),
                    DatabaseModel.Documents => await GetCollectionsAsync(cancellationToken).ConfigureAwait(false),
                    DatabaseModel.KeyValue => await GetKeySpacesAsync(cancellationToken).ConfigureAwait(false),
                    DatabaseModel.Blob => await GetBlobChildrenAsync(cancellationToken).ConfigureAwait(false),
                    _ => [],
                };
                return new([.. databaseChildren, _systemFolder]);
            }

            if (_catalogChildren.TryGetValue(node, out var children))
            {
                return new(children);
            }

            if (_systemFolder.Id == node)
            {
                children = _session.Model switch
                {
                    DatabaseModel.Sql => await GetSqlSystemChildrenAsync(node, cancellationToken).ConfigureAwait(false),
                    DatabaseModel.Documents => GetDocumentSystemChildren(node),
                    DatabaseModel.Graph => GetGraphSystemChildren(node),
                    DatabaseModel.KeyValue => [KeyValueFunctionsFolder(node),
                        await GetKeyValueStatisticsAsync(node, cancellationToken).ConfigureAwait(false)],
                    DatabaseModel.Blob => [BlobStatisticsNode(node)],
                    _ => [],
                };
                CacheCatalogChildren(node, children);
                return new(children);
            }

            if (node == _keyValueFunctionsFolder)
            {
                children = await GetKeyValueFunctionsAsync(node, cancellationToken).ConfigureAwait(false);
                CacheCatalogChildren(node, children);
                return new(children);
            }

            if (_documentCollections.TryGetValue(node, out var collection))
            {
                ToolNodeId folder = $"{node}/fields";
                return new([FieldsFolder(folder, _catalog.FindDocumentFields(collection.Name)), collection.Indexes]);
            }

            if (FindDocumentFieldNode(node) is { } target)
            {
                return await GetDocumentFieldBranchAsync(target.Folder, target.Collection, target.Path, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (_tables.TryGetValue(node, out var table))
            {
                return new(await GetTableChildrenAsync(node, table, cancellationToken).ConfigureAwait(false));
            }

            if (_views.TryGetValue(node, out var view))
            {
                var columns = await _catalog.GetColumnsAsync(view, cancellationToken).ConfigureAwait(false);
                return new([ColumnFolder(node, columns, [])]);
            }

            if (_previews.ContainsKey(node) || FindContainer(node) is not null)
            {
                return new([]);
            }

            throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
        }
        catch (Exception exception) when (_session.IsFailure(exception) || _session.Model == DatabaseModel.Documents && exception is FormatException)
        {
            var error = new ToolNode($"{node}/error", "Catalog unavailable", "lock", false, "error", [], WireSession.Describe(exception));
            if (node == _database.Id)
            {
                return _session.Model == DatabaseModel.Blob
                    ? new([error, .. GetUnlistedOpenedContainers(), _systemFolder])
                    : new([error, _systemFolder]);
            }
            if (node == _systemFolder.Id && _session.Model == DatabaseModel.KeyValue)
            {
                return new([KeyValueFunctionsFolder(node), error]);
            }
            return new([error]);
        }
    }

    public async ValueTask<ToolPanel> OpenPanelAsync(ToolNodeId node, ToolActionId action, CancellationToken cancellationToken = default)
    {
        string id = Guid.NewGuid().ToString("N");
        try
        {
            if (_previews.TryGetValue(node, out var preview) && action == preview.Action)
            {
                string language = _language!.Id;
                if (preview.Mode == PreviewMode.QueryOnly)
                {
                    return new ToolPanel(id, _session.Database, [new OpenDocumentView(language, _database.Id, preview.Text)]);
                }

                var results = await ExecuteAsync(new QueryRequest(language, preview.Text, _database.Id), cancellationToken)
                    .ConfigureAwait(false);
                return preview.Mode == PreviewMode.QueryAndResults
                    ? results with { Views = [new OpenDocumentView(language, _database.Id, preview.Text), .. results.Views] }
                    : results;
            }

            switch (action.Value)
            {
                case "database.container.open" when node == _database.Id && _session.Model == DatabaseModel.Blob:
                    return new ToolPanel(id, "Open a container by name",
                        [new FormView("container", "Open a container by name",
                            [new("name", "Container name", FormFieldKind.Text, true)], action, "Open")]);
                case "database.key.browse" when node == _database.Id && _session.Model == DatabaseModel.KeyValue:
                    return await KeyBrowser.ScanAsync(_session, id, cancellationToken: cancellationToken).ConfigureAwait(false);
                case "database.blob.browse" when FindContainer(node) is { } container:
                    return await BlobBrowser.ListAsync(_session, container.Label, id, cancellationToken: cancellationToken).ConfigureAwait(false);
                case blobStatisticsAction when node == _blobStatisticsNode:
                    return await GetBlobStatisticsAsync(id, cancellationToken).ConfigureAwait(false);
                default:
                    ValidateNode(node);
                    throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
            }
        }
        catch (Exception exception) when (_session.IsFailure(exception))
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
                    var opened = CreateContainerNode(fields.Required("name"));
                    _openedContainers.TryAdd(opened.Id, opened);
                    return new ToolCommandResult(ChangedNodes: [node]);
                }

                if (_session.Model == DatabaseModel.KeyValue)
                {
                    return await KeyBrowser.InvokeAsync(_session, command, fields, cancellationToken).ConfigureAwait(false);
                }
            }

            if (FindContainer(node) is { } container)
            {
                return await _blobs.InvokeAsync(_session, container.Label, command, fields, progress, cancellationToken)
                    .ConfigureAwait(false);
            }

            ValidateNode(node);
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
        }
        catch (Exception exception) when (_session.IsFailure(exception) || exception is IOException or UnauthorizedAccessException)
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

        return QueryRunner.ExecuteAsync(_session, request, OnStatementCompleted, cancellationToken);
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
        if (node != Parent.Id && node != _database.Id && node != _systemFolder.Id && node != _keyValueFunctionsFolder
            && !_previews.ContainsKey(node)
            && FindContainer(node) is null && !_catalogChildren.ContainsKey(node)
            && !_tables.ContainsKey(node) && !_views.ContainsKey(node) && !_documentCollections.ContainsKey(node)
            && FindDocumentFieldNode(node) is null)
        {
            throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
        }
    }

    private void ClearCatalog()
    {
        _catalog.Clear();
        _catalogChildren.Clear();
        _tables.Clear();
        _views.Clear();
        _documentCollections.Clear();
        _documentFieldFolders.Clear();
        _keyValueFunctionsFolder = null;
        _blobStatisticsNode = null;
        _previews.Clear();
        _listedContainers.Clear();
    }

    private void OnStatementCompleted(QueryExpression expression, bool succeeded)
    {
        bool catalogChanged = succeeded && expression switch
        {
            SqlQueryExpression sql => sql.CommandType is SqlQueryCommandType.Create or SqlQueryCommandType.Alter or SqlQueryCommandType.Drop
                || _catalog.HasSqlCatalog && sql.CommandType is SqlQueryCommandType.Begin or SqlQueryCommandType.Commit
                    or SqlQueryCommandType.Rollback or SqlQueryCommandType.RollbackToSavepoint,
            OqlCreateCollectionExpression or OqlDropCollectionExpression or OqlCreateIndexExpression or OqlDropIndexExpression => true,
            GqlQueryExpression { IsExplain: false } graph => graph.SchemaCommand is not null
                || graph.TransactionCommand is GqlTransactionCommand.Rollback or GqlTransactionCommand.RollbackToSavepoint
                || (graph.Composite is { } composite ? new GqlCompositeStage(composite).ContainsWrites()
                    : graph.Stages.Any(stage => stage.ContainsWrites())),
            _ => false,
        };
        if (catalogChanged)
        {
            ClearCatalog();
            _catalogChanged(_database.Id);
        }
        else if (expression is OqlInsertExpression or OqlUpsertExpression or OqlUpdateExpression or OqlDeleteExpression or OqlMergeExpression
            or OqlTransactionExpression { Command: OqlTransactionCommand.Begin or OqlTransactionCommand.Commit
                or OqlTransactionCommand.Rollback or OqlTransactionCommand.RollbackToSavepoint })
        {
            // An interrupted exchange can lose the acknowledgement of committed work.
            _catalog.ClearDocumentFields();
        }
    }

    private ToolNode CatalogFolder(ToolNodeId id, string label, string context, IReadOnlyList<ToolNode> children)
    {
        CacheCatalogChildren(id, children);
        return new ToolNode(id, label, "folder", children.Count != 0, context, [], Number(children.Count));
    }

    private void CacheCatalogChildren(ToolNodeId id, IReadOnlyList<ToolNode> children)
    {
        _catalogChildren[id] = children;
        foreach (ToolNode child in children)
        {
            if (!child.HasChildren)
            {
                _catalogChildren.TryAdd(child.Id, []);
            }
        }
    }

    private static IReadOnlyList<ToolProperty> Properties(params (string Name, string? Value)[] items)
        => [.. items.Where(item => item.Value is not null).Select(item => new ToolProperty(item.Name, item.Value!))];

    private static string? Number(long? number) => number?.ToString(CultureInfo.InvariantCulture);

    private static string DisplayIndexKind(string kind) => kind switch
    {
        "BTREE" => "b-tree",
        "FTS" or "FULLTEXT" => "full-text",
        _ => kind.ToLowerInvariant(),
    };

    private static string YesNo(bool value) => value ? "Yes" : "No";
}
