using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static partial class DocumentPlanExecutor
{
    // Adds the documents of the page. False when the graph ends before the page is full, which can
    // happen without a bound: a document found late is left out to keep the order.
    private static async ValueTask<bool> TryVectorPageAsync(DocumentDatabase database, DocumentOperation operation,
        DocumentPlan plan, DocumentVectorPath path, DocumentExpressionEvaluator evaluator,
        DocumentNestedExecutionContext? nested, SelectedRows rows, CancellationToken token)
    {
        var index = path.Index;
        var query = plan.Logical.Query;
        var snapshot = operation.Context.Snapshot;
        using var workspace = evaluator.Memory.Reserve();
        workspace.Charge(4096L + 96L * index.Dimension);
        var target = DocumentVectorValue.Read(evaluator.VectorOperand(path.Query, default, null), index.Similarity, token, index.Dimension);
        if (target is null) { return false; }

        int matched = 0;
        long read = 0;
        if (query.OrderBy[0].NullPlacement != OqlNullPlacement.Last)
        {
            // Retain the entire NULL tie so secondary keys and the ordinal
            // document identity tie break work across OFFSET boundaries.
            await using var cursor = database.Catalog.ResolveNulls(index).OpenCursor(snapshot, IndexKeyRange.All, cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false)) { await ConsiderAsync(cursor.CurrentEntryReference).ConfigureAwait(false); }
        }

        if (matched < path.Count)
        {
            // Reserve the core's array cap (64 bytes per visit, batches
            // included) before the upper descent or any candidate read.
            const int scanBytes = DocumentVectorPath.MaxVisits * 64;
            using var exploration = evaluator.Memory.Reserve();
            exploration.Charge(scanBytes + 4096L);
            await using var scan = database.Catalog.ResolveGraph(index).OpenScan(snapshot, target,
                DocumentVectorPath.MaxVisits, scanBytes, path.Breadth, token);
            double? boundary = null;
            while (true)
            {
                var batch = await scan.ReadBatchAsync(64, token).ConfigureAwait(false);
                if (batch.IsEmpty) { break; }
                for (int position = 0; position < batch.Length; position++)
                {
                    var match = batch.Span[position];
                    if (boundary is double last && match.Distance > last) { break; }
                    await ConsiderAsync(match.EntryReference).ConfigureAwait(false);
                    if (matched >= path.Count) { boundary = match.Distance; }
                }
                if (boundary is double end && batch.Span[^1].Distance > end) { break; }
            }
            // This covers both visit exhaustion and omissions required for
            // strict incremental order. NULLS LAST may also need the tail.
            if (matched < path.Count) { return false; }
        }
        return true;

        // The rows arrive in the order of their distances. The page puts those with equal keys in the order of their ids.
        async ValueTask ConsiderAsync(ulong reference)
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            operation.Session.LastQueryIndexEntriesRead++;
            if (database.Catalog.PostingDocument(index.CollectionId, reference, snapshot) is not { } entry ||
                path.IdentityRange?.Contains(entry.Id) == false) { return; }
            CountRead(ref read, path.MaxDocuments);
            using var scratch = evaluator.Memory.Reserve();
            scratch.Charge(128L + entry.Length);
            using var json = operation.ReadDocument(entry, out var content, scratch.Charge, token);
            var row = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version, ReturnsWholeDocument(query) ? content : default);
            if (!await MatchesAsync(query.Predicate, row, null, evaluator, nested).ConfigureAwait(false)) { return; }
            matched++;
            await rows.AddAsync(row).ConfigureAwait(false);
        }
    }
}
