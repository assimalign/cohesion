using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

/// <summary>
/// Passes the bytes of a document to operations of the engine that take the parsed document.
/// </summary>
internal static class DocumentContentExtensions
{
    extension(DocumentStorage storage)
    {
        internal async ValueTask<DocumentContentReference> WriteContentAsync(TransactionCoordinator coordinator,
            TransactionContext context, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            using var image = DocumentImage.Validate(content);
            return await storage.WriteContentAsync(coordinator, context, image, cancellationToken);
        }
    }

    extension(DocumentIndexKeys)
    {
        internal static HashSet<IndexKey> Read(ReadOnlyMemory<byte> content, DocumentIndexMetadata metadata, out bool distinct,
            CancellationToken cancellationToken = default, Action<long>? reserve = null, Action<object>? parsed = null)
        {
            if (reserve is not null) { DocumentImage.ReserveJson(content, cancellationToken, reserve); }
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
            parsed?.Invoke(document);
            return DocumentIndexKeys.Read(document.RootElement, metadata, out distinct, cancellationToken, reserve);
        }
    }
}
