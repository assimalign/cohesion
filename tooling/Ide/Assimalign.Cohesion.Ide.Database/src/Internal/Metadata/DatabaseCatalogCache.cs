using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    private readonly Dictionary<SqlObjectName, SqlTableDetails> _tables = [];
    private readonly ConcurrentDictionary<SqlObjectName, IReadOnlyList<SqlColumnMetadata>> _columns = new();
    private volatile SqlCatalog? _sql;
    private volatile GraphCatalog? _graph;
    private volatile IReadOnlyList<string>? _collections;

    public DatabaseCatalogCache(WireSession session) => _session = session;

    public bool HasSqlCatalog => _sql is not null;

    internal LanguageCatalog Snapshot(SqlObjectName? relation, bool incomplete)
    {
        var sql = _sql;
        SqlObjectName? resolved = null;
        if (relation is { } name && sql is not null)
        {
            // Even quoted names match without case. Use the catalog spelling for both
            // INFORMATION_SCHEMA filters and cache keys, including on a busy session.
            var comparer = StringComparer.OrdinalIgnoreCase;
            var schema = sql.Schemas.FirstOrDefault(item => comparer.Equals(item.Name, name.Schema));
            resolved = schema?.Tables.FirstOrDefault(table => comparer.Equals(table.Name.Name, name.Name))?.Name
                ?? schema?.Views.FirstOrDefault(view => comparer.Equals(view.Name.Name, name.Name))?.Name;
        }
        return new(sql, resolved is { } key ? _columns.GetValueOrDefault(key) : null, _graph, _collections, incomplete, resolved);
    }

    public async ValueTask<IReadOnlyList<string>> GetCollectionsAsync(CancellationToken cancellationToken = default)
    {
        if (_collections is null)
        {
            var connection = await _session.ConnectAsync<DocumentConnection>(cancellationToken).ConfigureAwait(false);
            _collections = await connection.GetCollectionsAsync(cancellationToken).ConfigureAwait(false);
        }
        return _collections;
    }

    public async ValueTask<SqlCatalog> GetSqlAsync(CancellationToken cancellationToken = default)
        => _sql ??= await SqlCatalogReader.ReadAsync(
            await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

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
            columns = await SqlCatalogReader.ReadColumnsAsync(connection, name, cancellationToken).ConfigureAwait(false);
            _columns[name] = columns;
        }

        return columns;
    }

    public async ValueTask<GraphCatalog> GetGraphAsync(CancellationToken cancellationToken = default)
        => _graph ??= await GraphCatalogReader.ReadAsync(
            await _session.ConnectAsync<GraphConnection>(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    public void Clear()
    {
        _sql = null;
        _tables.Clear();
        _columns.Clear();
        _graph = null;
        _collections = null;
    }
}
