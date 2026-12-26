using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

/// <summary>
/// Exercises the engine's catalog operations without a statement memory grant or analyzer.
/// </summary>
internal static class DocumentCatalogExtensions
{
    extension(DocumentCatalog catalog)
    {
        internal async ValueTask<string?> SaveDocumentAsync(DocumentCatalogEntry document, TransactionContext context,
            CancellationToken cancellationToken = default)
        {
            using var image = catalog.OpenImage(document);
            return await catalog.SaveDocumentAsync(document, image, context, cancellationToken, long.MaxValue);
        }

        internal ValueTask DeleteDocumentAsync(Guid collectionId, string name, TransactionContext context,
            CancellationToken cancellationToken = default)
            => catalog.DeleteDocumentAsync(collectionId, name, context, cancellationToken, long.MaxValue);

        internal ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, string path,
            TransactionContext context, CancellationToken cancellationToken = default)
            => catalog.CreateIndexAsync(collectionId, name, [DocumentIndexKey.Scalar(path)], false, false, context, cancellationToken);

        internal ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, IReadOnlyList<string> paths,
            bool isUnique, TransactionContext context, CancellationToken cancellationToken = default)
            => catalog.CreateIndexAsync(collectionId, name, paths.Select(DocumentIndexKey.Scalar).ToArray(),
                isUnique, false, context, cancellationToken);

        internal ValueTask<DocumentIndexMetadata> CreateIndexAsync(Guid collectionId, string name, IReadOnlyList<DocumentIndexKey> keys,
            bool isUnique, bool includeMissing, TransactionContext context, CancellationToken cancellationToken = default)
            => catalog.CreateIndexAsync(collectionId, name, keys, isUnique, includeMissing, 0, context, cancellationToken);

        internal ValueTask<IReadOnlyList<DocumentCatalogEntry>> SearchIndexAsync(Guid collectionId, string indexName,
            object? lower, bool includeLower, object? upper, bool includeUpper, TransactionSnapshot snapshot,
            CancellationToken cancellationToken = default)
            => catalog.SearchIndexAsync(collectionId, indexName, [], null, lower, includeLower, upper, includeUpper,
                snapshot, cancellationToken);

        internal async ValueTask<IReadOnlyList<DocumentCatalogEntry>> SearchIndexAsync(Guid collectionId, string indexName,
            IReadOnlyList<object> equalityPrefix, DocumentIndexList? list, object? lower, bool includeLower, object? upper, bool includeUpper,
            TransactionSnapshot snapshot, CancellationToken cancellationToken = default)
            => (await catalog.SearchIndexAsync(collectionId, indexName, equalityPrefix, list, lower, includeLower, upper, includeUpper,
                new DocumentSearchLimits(null, long.MaxValue, long.MaxValue), snapshot, cancellationToken))!;
    }
}
