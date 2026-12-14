using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record LanguageCatalog(SqlCatalog? Sql, IReadOnlyList<SqlColumnMetadata>? Columns,
    GraphCatalog? Graph, IReadOnlyList<string>? Collections, bool Incomplete, SqlObjectName? Relation = null,
    DocumentFieldSample? Fields = null, ImmutableDictionary<string, ImmutableArray<string>>? SystemTypes = null);

internal sealed partial class DatabaseWorkspace
{
    internal CatalogNames? CachedNames(string language) => _language?.Id == language ? _catalog.Names : null;

    internal async ValueTask<LanguageCatalog> ReadLanguageCatalogAsync(string language, SqlObjectName? relation,
        string? collection = null, string? schema = null, CancellationToken cancellationToken = default)
    {
        if (_language?.Id != language)
        {
            return new(null, null, null, null, false);
        }
        if (!await _gate.WaitAsync(1500, cancellationToken).ConfigureAwait(false))
        {
            return _catalog.Snapshot(relation, collection, incomplete: true);
        }

        try
        {
            if (_disposed)
            {
                return new(null, null, null, null, false);
            }
            switch (language)
            {
                case "sql" when SqlCatalogReader.IsSystemSchema(schema ?? relation?.Schema):
                case "oql" when DocumentsCatalogReader.IsSystemSchema(schema):
                    _catalog.LoadSystemTypes();
                    break;
                case "sql":
                    await _catalog.GetSqlAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case "gql":
                    await _catalog.GetGraphAsync(cancellationToken).ConfigureAwait(false);
                    break;
                case "oql":
                    var documents = await _catalog.GetDocumentsAsync(cancellationToken).ConfigureAwait(false);
                    if (documents.HasMetadata && collection is not null && documents.Collections.Any(item => item.Name == collection))
                    {
                        await _catalog.GetDocumentFieldsAsync(collection, cancellationToken).ConfigureAwait(false);
                    }
                    break;
            }
            var catalog = _catalog.Snapshot(relation, collection, incomplete: false);
            if (catalog is { Relation: { } name, Columns: null })
            {
                var columns = await _catalog.GetColumnsAsync(name, cancellationToken).ConfigureAwait(false);
                return catalog with { Columns = columns };
            }
            return catalog;
        }
        catch (Exception error) when (WireSession.IsFailure(error) || language == "oql" && error is FormatException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _catalog.Snapshot(relation, collection, incomplete: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}
