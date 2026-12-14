using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record LanguageCatalog(SqlCatalog? Sql, IReadOnlyList<SqlColumnMetadata>? Columns,
    GraphCatalog? Graph, IReadOnlyList<string>? Collections, bool Incomplete, SqlObjectName? Relation = null);

internal sealed partial class DatabaseWorkspace
{
    internal async ValueTask<LanguageCatalog> ReadLanguageCatalogAsync(string language, SqlObjectName? relation,
        CancellationToken cancellationToken = default)
    {
        if (_language?.Id != language)
        {
            return new(null, null, null, null, false);
        }
        if (!await _gate.WaitAsync(1500, cancellationToken).ConfigureAwait(false))
        {
            return _catalog.Snapshot(relation, incomplete: true);
        }

        try
        {
            if (_disposed)
            {
                return new(null, null, null, null, false);
            }
            switch (language)
            {
                case "sql":
                    await _catalog.GetSqlAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case "gql":
                    await _catalog.GetGraphAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case "oql":
                    await _catalog.GetCollectionsAsync(cancellationToken).ConfigureAwait(false);
                    break;
            }
            var catalog = _catalog.Snapshot(relation, incomplete: false);
            if (catalog is { Relation: { } name, Columns: null })
            {
                var columns = await _catalog.GetColumnsAsync(name, cancellationToken).ConfigureAwait(false);
                return catalog with { Columns = columns };
            }
            return catalog;
        }
        catch (Exception error) when (WireSession.IsFailure(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _catalog.Snapshot(relation, incomplete: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}
