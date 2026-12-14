using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Access is serialized by the workspace session gate. Cache only complete reads.
internal sealed class DatabaseCatalogCache
{
    private readonly WireSession _session;
    private readonly Dictionary<SqlObjectName, SqlTableDetails> _tables = [];
    private readonly Dictionary<SqlObjectName, IReadOnlyList<SqlColumnMetadata>> _viewColumns = [];
    private SqlCatalog? _sql;
    private GraphCatalog? _graph;

    public DatabaseCatalogCache(WireSession session) => _session = session;

    public bool HasSqlCatalog => _sql is not null;

    public async ValueTask<SqlCatalog> GetSqlAsync(CancellationToken cancellationToken = default)
        => _sql ??= await SqlCatalogReader.ReadAsync(
            await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    public async ValueTask<SqlTableDetails> GetTableAsync(SqlObjectName name, CancellationToken cancellationToken = default)
    {
        if (!_tables.TryGetValue(name, out var table))
        {
            var catalog = await GetSqlAsync(cancellationToken).ConfigureAwait(false);
            var connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
            table = await SqlCatalogReader.ReadTableAsync(connection, name, catalog.Ownership, cancellationToken).ConfigureAwait(false);
            _tables.Add(name, table);
        }

        return table;
    }

    public async ValueTask<IReadOnlyList<SqlColumnMetadata>> GetViewColumnsAsync(SqlObjectName name,
        CancellationToken cancellationToken = default)
    {
        if (!_viewColumns.TryGetValue(name, out var columns))
        {
            var connection = await _session.ConnectAsync<SqlConnection>(cancellationToken).ConfigureAwait(false);
            columns = await SqlCatalogReader.ReadColumnsAsync(connection, name, cancellationToken).ConfigureAwait(false);
            _viewColumns.Add(name, columns);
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
        _viewColumns.Clear();
        _graph = null;
    }
}
