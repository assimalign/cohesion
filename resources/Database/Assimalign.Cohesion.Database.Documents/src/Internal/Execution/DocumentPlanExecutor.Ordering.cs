using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // Adds the rows of a select that takes its order from an index, or that needs any one row of it. False
    // when the documents of one key do not fit in the statement's memory: the caller reads the whole input then.
    private static async ValueTask<bool> TryReadOrderedAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, DocumentOrderedIndexCandidate consumed, DocumentExpressionEvaluator evaluator,
        DocumentNestedExecutionContext? nested, SelectedRows rows, CancellationToken cancellationToken)
    {
        var query = plan.Logical.Query;
        var seek = consumed.Path;
        var memory = evaluator.Memory;
        using var listed = memory.Reserve();
        var bucket = new List<DocumentCatalogEntry>();
        ReadOnlyMemory<byte> prefix = default;
        long limit = 0;
        await using var cursor = database.Catalog.ReadIndexInOrderAsync(seek.Index, seek.EqualityPrefix ?? [],
            seek.Lower?.Value, seek.Lower?.Inclusive ?? false, seek.Upper?.Value, seek.Upper?.Inclusive ?? false,
            consumed.Ordering.Reverse, operation.Context.Snapshot,
            () => operation.Session.LastQueryIndexEntriesRead++, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (await cursor.MoveNextAsync().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            operation.EnsureActive();
            var current = cursor.Current;
            if (plan.Access.IdentityRange?.Contains(current.Document.Id) == false) { continue; }
            if (bucket.Count > 0 && !current.Key.Encoded.Span.StartsWith(prefix.Span) &&
                await AddBucketAsync().ConfigureAwait(false)) { return true; }
            if (bucket.Count == 0)
            {
                // Keep the charged prefix across moves without retaining its leaf.
                var borrowed = DocumentIndexKeys.OrderPrefix(current.Key, consumed.Ordering.OrderPrefixKeys);
                listed.Charge(64L + borrowed.Length);
                prefix = borrowed.ToArray();

                // The rows of the page need memory as well.
                limit = listed.Bytes + memory.Remaining / 2;
            }
            int capacity = bucket.Count < bucket.Capacity ? bucket.Capacity : Math.Max(4, checked(bucket.Capacity * 2));
            long bytes = 192L + 64L + memory.ValueBytes(current.Document.Id) + (capacity - bucket.Capacity) * 96L;
            if (bytes > limit - listed.Bytes) { return false; }
            listed.Charge(bytes);
            bucket.Capacity = capacity;
            bucket.Add(current.Document);

            // The order among equal keys means nothing here, so no document waits for the next entry.
            if (plan.Logical.AsksForAnyRow && await AddBucketAsync().ConfigureAwait(false)) { return true; }
        }
        await AddBucketAsync().ConfigureAwait(false);
        return true;

        async ValueTask<bool> AddBucketAsync()
        {
            if (bucket.Count > 1)
            {
                // Physical duplicate order is entry-reference/writer, and reverse scans
                // reverse those ties. OQL always uses ascending document identity instead.
                bucket.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
                string? previous = null;
                bucket.RemoveAll(entry =>
                {
                    bool isRepeated = entry.Id == previous;
                    previous = entry.Id;
                    return isRepeated;
                });
            }
            foreach (var row in ReadDocuments(operation, bucket, readsContent: true, ReturnsWholeDocument(query), evaluator, cancellationToken))
            {
                if (!await MatchesAsync(query.Predicate, row, null, evaluator, nested).ConfigureAwait(false)) { continue; }
                await rows.AddAsync(row).ConfigureAwait(false);
                if (rows.IsComplete) { return true; }
            }
            bucket.Clear();

            // The backing array is used again for the next key and stays charged.
            listed.Rewind(bucket.Capacity * 96L);
            return false;
        }
    }
}
