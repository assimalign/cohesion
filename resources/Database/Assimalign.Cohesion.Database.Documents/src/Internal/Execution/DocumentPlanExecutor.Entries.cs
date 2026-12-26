using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // The documents that an access path finds, in the order of their ids or of their ranks. A list is
    // charged to the reservation. Named documents and the collection are read while the caller consumes them.
    private static async ValueTask<IEnumerable<DocumentCatalogEntry>> ReadEntriesAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentAccessPath access, bool descending,
        DocumentAggregateMemory.Reservation listed, DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested,
        CancellationToken cancellationToken)
    {
        if (access is DocumentOrderingPath ordering) { access = ordering.Input; }
        if (access is DocumentIdentityPath named) { return FindDocuments(database, operation, collection, named, descending, cancellationToken); }
        var ids = access.IdentityRange;

        // The rows of the result need memory as well. An index entry costs about as much as a document
        // of the range, so an index that has more entries is no help.
        var limits = new DocumentSearchLimits(ids, Bytes: operation.GetStatementMemory(cancellationToken).Remaining / 2,
            Entries: ids is null ? long.MaxValue : database.Catalog.CountDocuments(collection.Id, ids).Count);
        var entries = await ReadListAsync(database, operation, collection, access, limits, evaluator, nested, cancellationToken).ConfigureAwait(false);
        if (entries is null)
        {
            return database.Catalog.EnumerateDocuments(collection.Id, operation.Context.Snapshot, ids, descending, cancellationToken)
                .Select(document => document.Entry);
        }
        if (access is DocumentSearchPath)
        {
            // The search keeps its documents for their scores. What it charged for them covers the list.
            return descending ? entries.Reverse() : entries;
        }
        listed.Charge(entries.Sum(entry => entry.ListedBytes));
        return Consume(entries.Chunk(64).ToArray(), descending, listed);
    }

    private static IEnumerable<DocumentCatalogEntry> FindDocuments(DocumentDatabase database, DocumentOperation operation,
        DocumentCollectionMetadata collection, DocumentIdentityPath named, bool descending, CancellationToken cancellationToken)
    {
        for (int index = 0; index < named.Ids.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            operation.Session.LastQueryKeyLookups++;
            string id = named.Ids[descending ? named.Ids.Count - 1 - index : index];
            if (database.Catalog.FindDocument(collection.Id, id, operation.Context.Snapshot) is { } entry) { yield return entry; }
        }
    }

    // Hands a list over block by block. The memory of a block is free for the rows of the result as
    // soon as its documents are read.
    private static IEnumerable<DocumentCatalogEntry> Consume(DocumentCatalogEntry[][] blocks, bool descending,
        DocumentAggregateMemory.Reservation listed)
    {
        for (int read = 0; read < blocks.Length; read++)
        {
            ref var place = ref blocks[descending ? blocks.Length - 1 - read : read];
            var block = place;
            place = [];
            long bytes = 0;
            for (int index = 0; index < block.Length; index++)
            {
                var entry = block[descending ? block.Length - 1 - index : index];
                bytes += entry.ListedBytes;
                yield return entry;
            }
            listed.Rewind(listed.Bytes - bytes);
        }
    }

    // Null when the path has no list, or none within its limits. The collection is read then.
    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>?> ReadListAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentAccessPath access, DocumentSearchLimits limits,
        DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested, CancellationToken cancellationToken)
    {
        switch (access)
        {
            case DocumentIndexPath seek:
                return await database.Catalog.SearchIndexAsync(collection.Id, seek.Index.Name, seek.EqualityPrefix ?? [], seek.List,
                    seek.Lower?.Value, seek.Lower?.Inclusive ?? false, seek.Upper?.Value, seek.Upper?.Inclusive ?? false,
                    limits, operation.Context.Snapshot, cancellationToken).ConfigureAwait(false);
            case DocumentIntersectionPath intersection:
                return await ReadIntersectionAsync(database, operation, collection, intersection, limits, evaluator, cancellationToken).ConfigureAwait(false);
            case DocumentSpatialRangePath spatial:
                var candidates = await SpatialCandidatesAsync(database, operation, spatial, limits, evaluator, cancellationToken).ConfigureAwait(false);
                return candidates is null ? null : SortById(candidates);
            case DocumentSearchPath search:
                var found = await nested!.SearchAsync(search, cancellationToken).ConfigureAwait(false);
                return search.RankOrdered || found is null ? found : SortById(found);
            default:
                return null;
        }
    }

    private static DocumentCatalogEntry[] SortById(IEnumerable<DocumentCatalogEntry> entries)
    {
        var sorted = entries.ToArray();
        Array.Sort(sorted, static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        return sorted;
    }

    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>?> ReadIntersectionAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentIntersectionPath intersection,
        DocumentSearchLimits limits, DocumentExpressionEvaluator evaluator, CancellationToken cancellationToken)
    {
        IReadOnlyList<DocumentCatalogEntry>? matches = null;
        foreach (var input in intersection.Inputs)
        {
            operation.EnsureActive();
            var candidates = await ReadListAsync(database, operation, collection, input, limits, evaluator, null, cancellationToken).ConfigureAwait(false);
            if (candidates is null) { continue; }
            if (matches is null) { matches = candidates; continue; }
            var merged = new List<DocumentCatalogEntry>(Math.Min(matches.Count, candidates.Count));
            int left = 0, right = 0;
            while (left < matches.Count && right < candidates.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                operation.EnsureActive();
                int comparison = string.CompareOrdinal(matches[left].Id, candidates[right].Id);
                if (comparison == 0) { merged.Add(matches[left++]); right++; }
                else if (comparison < 0) { left++; }
                else { right++; }
            }
            matches = merged;
            if (matches.Count == 0) { break; }
        }
        return matches;
    }

    // Reads the documents one after the other. Each is lent until the next one is asked for. A select
    // that needs no content gets the ids and the versions of the catalog.
    private static IEnumerable<DocumentEvaluationContext> ReadDocuments(DocumentOperation operation,
        IEnumerable<DocumentCatalogEntry> entries, bool readsContent, bool keepsBytes, DocumentExpressionEvaluator evaluator, CancellationToken cancellationToken)
    {
        using var lent = evaluator.Memory.Reserve();
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            operation.EnsureActive();
            lent.Rewind(0);
            if (!readsContent)
            {
                lent.Charge(128L);
                yield return new DocumentEvaluationContext(default, entry.Id, entry.Version);
                continue;
            }
            lent.Charge(128L + entry.Length);
            using var json = operation.ReadDocument(entry, out var content);
            yield return new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version, keepsBytes ? content : default);
        }
    }
}
