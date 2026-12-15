using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Only a gate holder populates or invalidates the cache. Publish complete, immutable
// results so an editor that times out waiting for the gate can still read them.
internal sealed class DatabaseCatalogCache
{
    private readonly WireSession _session;
    // The gate holder publishes a complete index after each load. An edit only takes a reference.
    private volatile CatalogNames _names = CatalogNames.Empty;
    internal CatalogNames Names => _names;
    private readonly Dictionary<SqlObjectName, SqlTableDetails> _tables = [];
    private readonly ConcurrentDictionary<SqlObjectName, IReadOnlyList<SqlColumnMetadata>> _columns = new();
    private readonly ConcurrentDictionary<string, DocumentFieldSample> _fields = new(StringComparer.Ordinal);
    private volatile SqlCatalog? _sql;
    private volatile GraphCatalog? _graph;
    private volatile DocumentsCatalog? _documents;
    private volatile IReadOnlyList<string>? _collections;

    public DatabaseCatalogCache(WireSession session) => _session = session;

    public bool HasSqlCatalog => _sql is not null || _names.SystemTypes.Count != 0;

    public string? FirstCollection => _collections?.FirstOrDefault();

    internal ImmutableDictionary<string, ImmutableArray<string>> LoadSystemTypes()
    {
        if (_names.SystemTypes.Count == 0)
        {
            _names = _names with
            {
                SystemTypes = _session.Model switch
                {
                    DatabaseModel.Sql => SqlCatalogReader.SystemViews,
                    DatabaseModel.Documents => DocumentsCatalogReader.SystemTypes,
                    _ => _names.SystemTypes,
                },
            };
        }

        return _names.SystemTypes;
    }

    internal LanguageCatalog Snapshot(SqlObjectName? relation, string? collection, bool incomplete)
    {
        var sql = _sql;
        var systemTypes = _names.SystemTypes;
        SqlObjectName? resolved = null;
        if (relation is { } name)
        {
            // Even quoted names match without case. Use the catalog spelling for both
            // INFORMATION_SCHEMA filters and cache keys, including on a busy session.
            var comparer = StringComparer.OrdinalIgnoreCase;
            if (systemTypes.TryGetKey(name.Schema, out var systemSchema)
                && systemTypes[systemSchema].FirstOrDefault(view => comparer.Equals(view, name.Name)) is { } systemView)
            {
                resolved = new SqlObjectName(systemSchema, systemView);
            }
            else
            {
                var schema = sql?.Schemas.FirstOrDefault(item => comparer.Equals(item.Name, name.Schema));
                resolved = schema?.Tables.FirstOrDefault(table => comparer.Equals(table.Name.Name, name.Name))?.Name
                    ?? schema?.Views.FirstOrDefault(view => comparer.Equals(view.Name.Name, name.Name))?.Name;
            }
        }
        return new(sql, resolved is { } key ? _columns.GetValueOrDefault(key) : null, _graph, _collections, incomplete,
            resolved, collection is null ? null : FindDocumentFields(collection), systemTypes);
    }

    public async ValueTask<DocumentsCatalog> GetDocumentsAsync(CancellationToken cancellationToken = default)
    {
        if (_documents is null)
        {
            var connection = await _session.ConnectAsync<DocumentConnection>(cancellationToken).ConfigureAwait(false);
            var catalog = await DocumentsCatalogReader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            _collections = catalog.Collections.Select(collection => collection.Name).ToImmutableArray();
            _names = _names with { Types = _collections.ToImmutableHashSet(StringComparer.Ordinal) };
            _documents = catalog;
        }
        return _documents;
    }

    public DocumentFieldSample? FindDocumentFields(string collection) => _fields.GetValueOrDefault(collection);

    public async ValueTask<DocumentFieldSample> GetDocumentFieldsAsync(string collection, CancellationToken cancellationToken = default)
    {
        if (!_fields.TryGetValue(collection, out var fields))
        {
            var connection = await _session.ConnectAsync<DocumentConnection>(cancellationToken).ConfigureAwait(false);
            fields = await DocumentsCatalogReader.ReadFieldsAsync(connection, collection, cancellationToken).ConfigureAwait(false);
            _fields[collection] = fields;
            var names = fields.Children.Values.SelectMany(children => children).Select(field => field.Name).OfType<string>();
            _names = _names with { Properties = _names.Properties.Union(names) };
        }
        return fields;
    }

    public void ClearDocumentFields()
    {
        _fields.Clear();
        _names = _names with { Properties = _names.Properties.Clear() };
    }

    public async ValueTask<SqlCatalog> GetSqlAsync(CancellationToken cancellationToken = default)
    {
        if (_sql is null)
        {
            var connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
            var sql = await SqlCatalogReader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            var comparer = StringComparer.OrdinalIgnoreCase;
            _names = _names with
            {
                Types = sql.Schemas.SelectMany(schema => schema.Tables.Select(table => table.Name.Name)
                    .Concat(schema.Views.Select(view => view.Name.Name))).ToImmutableHashSet(comparer),
                Functions = sql.Functions.Select(f => f.Name).ToImmutableHashSet(comparer),
            };
            _sql = sql;
        }
        return _sql;
    }

    public async ValueTask<SqlTableDetails> GetTableAsync(SqlObjectName name, CancellationToken cancellationToken = default)
    {
        if (!_tables.TryGetValue(name, out var table))
        {
            var catalog = await GetSqlAsync(cancellationToken).ConfigureAwait(false);
            var connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
            var columns = await GetColumnsAsync(name, cancellationToken).ConfigureAwait(false);
            table = await SqlCatalogReader.ReadTableAsync(connection, name, catalog.Ownership, columns, cancellationToken)
                .ConfigureAwait(false);
            _tables.Add(name, table);
        }

        return table;
    }

    public async ValueTask<IReadOnlyList<SqlColumnMetadata>> GetColumnsAsync(SqlObjectName name,
        CancellationToken cancellationToken = default)
    {
        if (!_columns.TryGetValue(name, out var columns))
        {
            var connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
            columns = SqlCatalogReader.IsSystemSchema(name.Schema)
                ? await SqlCatalogReader.ReadSystemColumnsAsync(connection, name, cancellationToken).ConfigureAwait(false)
                : await SqlCatalogReader.ReadColumnsAsync(connection, name, cancellationToken).ConfigureAwait(false);
            _columns[name] = columns;
            _names = _names with
            {
                Properties = _names.Properties.WithComparer(StringComparer.OrdinalIgnoreCase).Union(columns.Select(column => column.Name)),
            };
        }

        return columns;
    }

    public async ValueTask<GraphCatalog> GetGraphAsync(CancellationToken cancellationToken = default)
    {
        if (_graph is null)
        {
            var connection = await _session.ConnectAsync<GraphConnection>(cancellationToken).ConfigureAwait(false);
            var graph = await GraphCatalogReader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
            var definitions = graph.Labels.Concat(graph.RelationshipTypes);
            _names = new CatalogNames(definitions.Select(item => item.Name).ToImmutableHashSet(StringComparer.Ordinal),
                definitions.SelectMany(item => item.Properties).Select(key => key.Name).ToImmutableHashSet(StringComparer.Ordinal),
                []);
            _graph = graph;
        }
        return _graph;
    }

    public void Clear()
    {
        _sql = null;
        _tables.Clear();
        _columns.Clear();
        _graph = null;
        _documents = null;
        _collections = null;
        _fields.Clear();
        _names = CatalogNames.Empty;
    }
}
