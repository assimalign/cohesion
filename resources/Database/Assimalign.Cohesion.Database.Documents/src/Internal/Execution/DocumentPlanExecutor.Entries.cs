using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // The documents that an access path finds, in the order of their ids or of their ranks. Named documents
    // and the collection are read while the caller consumes them. A caller that is better off without the
    // documents than with more than a number of them passes that number.
    private static async ValueTask<IEnumerable<DocumentCatalogEntry>> ReadEntriesAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentAccessPath access, bool descending,
        DocumentExpressionEvaluator evaluator, DocumentNestedExecutionContext? nested, CancellationToken cancellationToken, int most = int.MaxValue)
    {
        if (access is DocumentOrderingPath ordering) { access = ordering.Input; }
        if (access is DocumentSearchPath search)
        {
            // The hits are read when every row has to be one of them. The search keeps them for their scores,
            // and what it charged for them covers the list.
            if (await nested!.SearchAsync(search, cancellationToken).ConfigureAwait(false) is { } hits)
            {
                if (!search.RankOrdered)
                {
                    hits = await NarrowAsync(database, operation, collection, search.Input, SortById(hits), evaluator, cancellationToken).ConfigureAwait(false);
                }
                return descending ? hits.Reverse() : hits;
            }
            access = search.Input;
        }
        if (access is DocumentIdentityPath named) { return FindDocuments(database, operation, collection, named, descending, cancellationToken); }
        var ids = access.IdentityRange;

        // The rows of the result need memory as well. An index entry costs about as much as a document
        // of the range, so an index that has more entries is no help.
        var memory = operation.GetStatementMemory(cancellationToken);
        var limits = new DocumentSearchLimits(ids, Bytes: memory.Remaining / 2,
            Entries: Math.Min(most, ids is null ? long.MaxValue : database.Catalog.CountDocuments(collection.Id, ids).Count));
        var entries = await ReadListAsync(database, operation, collection, access, limits, evaluator, cancellationToken).ConfigureAwait(false);
        if (entries is null)
        {
            if (most < int.MaxValue && !(access is DocumentScanPath && DocumentPlanner.Expected(access) <= most)) { throw memory.Exceeded(); }
            return database.Catalog.EnumerateDocuments(collection.Id, operation.Context.Snapshot, ids, descending, cancellationToken)
                .Select(document => document.Entry);
        }
        return Consume(database, operation, collection.Id, entries.Chunk(64).ToArray(), ids, descending, cancellationToken);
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

    // Hands a list over. An entry gives its memory to the rows of the result when it is handed over. When they
    // need more, the list is dropped, and the documents behind the last one are read from the collection: the
    // complete predicate filters them.
    private static IEnumerable<DocumentCatalogEntry> Consume(DocumentDatabase database, DocumentOperation operation, Guid collectionId,
        DocumentCatalogEntry[][] blocks, RecordNameRange? ids, bool descending, CancellationToken cancellationToken)
    {
        var memory = operation.GetStatementMemory(cancellationToken);
        using var list = memory.Keep(blocks);
        string? last = null;
        for (int read = 0; read < blocks.Length && !list.IsDropped; read++)
        {
            ref var place = ref blocks[descending ? blocks.Length - 1 - read : read];
            var block = place;
            place = [];
            for (int index = 0; index < block.Length && !list.IsDropped; index++)
            {
                int at = descending ? block.Length - 1 - index : index;
                var entry = block[at];
                block[at] = default;
                list.Release(entry.ListedBytes);
                last = entry.Id;
                yield return entry;
            }
        }
        if (!list.IsDropped) { yield break; }
        ids ??= new RecordNameRange(null, false, null, false);
        if (last is not null) { ids = descending ? ids with { Upper = last, IncludesUpper = false } : ids with { Lower = last, IncludesLower = false }; }
        foreach (var (entry, _) in database.Catalog.EnumerateDocuments(collectionId, operation.Context.Snapshot, ids, descending, cancellationToken))
        { yield return entry; }
    }

    // Leaves out the hits that the other conditions do not name, so that their documents are not read. An
    // index with more entries than there are hits is no help.
    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>> NarrowAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentAccessPath input,
        IReadOnlyList<DocumentCatalogEntry> hits, DocumentExpressionEvaluator evaluator, CancellationToken cancellationToken)
    {
        if (input is DocumentIdentityPath named)
        {
            var ids = named.Ids.ToHashSet(StringComparer.Ordinal);
            return hits.Where(hit => ids.Contains(hit.Id)).ToArray();
        }
        if (!(DocumentPlanner.Expected(input) < hits.Count)) { return hits; }
        var limits = new DocumentSearchLimits(input.IdentityRange, Bytes: operation.GetStatementMemory(cancellationToken).Remaining / 2,
            Entries: hits.Count);
        var others = await ReadListAsync(database, operation, collection, input, limits, evaluator, cancellationToken).ConfigureAwait(false);
        return others is null ? hits : Common(hits, others, operation, cancellationToken);
    }

    // The entries that both lists have. Both are in the order of the ids.
    private static List<DocumentCatalogEntry> Common(IReadOnlyList<DocumentCatalogEntry> left, IReadOnlyList<DocumentCatalogEntry> right,
        DocumentOperation operation, CancellationToken cancellationToken)
    {
        var common = new List<DocumentCatalogEntry>(Math.Min(left.Count, right.Count));
        int i = 0, j = 0;
        while (i < left.Count && j < right.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            operation.EnsureActive();
            int comparison = string.CompareOrdinal(left[i].Id, right[j].Id);
            if (comparison == 0) { common.Add(left[i++]); j++; }
            else if (comparison < 0) { i++; }
            else { j++; }
        }
        return common;
    }

    // Null when the path has no list, or none within its limits. The collection is read then.
    private static async ValueTask<IReadOnlyList<DocumentCatalogEntry>?> ReadListAsync(DocumentDatabase database,
        DocumentOperation operation, DocumentCollectionMetadata collection, DocumentAccessPath access, DocumentSearchLimits limits,
        DocumentExpressionEvaluator evaluator, CancellationToken cancellationToken)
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
            var candidates = await ReadListAsync(database, operation, collection, input, limits, evaluator, cancellationToken).ConfigureAwait(false);
            if (candidates is null) { continue; }
            if (matches is null) { matches = candidates; continue; }
            matches = Common(matches, candidates, operation, cancellationToken);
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
