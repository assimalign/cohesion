using System;
using System.Collections.Generic;
using System.Text.Json;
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
        DocumentPlan plan, DocumentVectorPath path, DocumentExpressionEvaluator evaluator, SelectedRows rows,
        CancellationToken token)
    {
        var index = path.Index;
        var query = plan.Logical.Query;
        var snapshot = operation.Context.Snapshot;
        using var sources = evaluator.Memory.Reserve();
        sources.Charge(4096L + 96L * index.Dimension);
        var target = DocumentVectorValue.Read(evaluator.VectorOperand(path.Query, default, null), index.Similarity, token, index.Dimension);
        if (target is null) { return false; }

        var matches = new List<DocumentEvaluationContext>();
        if (query.OrderBy[0].NullPlacement != OqlNullPlacement.Last)
        {
            // Retain the entire NULL tie so secondary keys and the ordinal
            // document identity tie break work across OFFSET boundaries.
            await using var cursor = database.Catalog.ResolveNulls(index).OpenCursor(snapshot, IndexKeyRange.All, cancellationToken: token);
            while (await cursor.MoveNextAsync(token).ConfigureAwait(false)) { Consider(cursor.CurrentEntryReference); }
        }

        if (matches.Count < path.Count)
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
                foreach (var match in batch.Span)
                {
                    if (boundary is double last && match.Distance > last) { break; }
                    Consider(match.EntryReference);
                    if (matches.Count >= path.Count) { boundary = match.Distance; }
                }
                if (boundary is double end && batch.Span[^1].Distance > end) { break; }
            }
            // This covers both visit exhaustion and omissions required for
            // strict incremental order. NULLS LAST may also need the tail.
            if (matches.Count < path.Count) { return false; }
        }

        matches.Sort(static (left, right) => string.CompareOrdinal(left.Id, right.Id));
        foreach (var match in matches) { await rows.AddAsync(match).ConfigureAwait(false); }
        return true;

        void Consider(ulong reference)
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            operation.Session.LastQueryIndexEntriesRead++;
            if (database.Catalog.PostingDocument(index.CollectionId, reference, snapshot) is not { } entry ||
                path.IdentityRange?.Contains(entry.Id) == false) { return; }
            using var scratch = evaluator.Memory.Reserve();
            scratch.Charge(128L + entry.Length);
            operation.Session.LastQueryDocumentsRead++;
            var document = database.ReadDocument(entry);
            DocumentIndexKeys.ReserveDom(document.Content, 0, token, scratch.Charge);
            using var json = JsonDocument.Parse(document.Content, new JsonDocumentOptions { MaxDepth = 128 });
            var row = new DocumentEvaluationContext(json.RootElement, entry.Id, entry.Version,
                ReturnsWholeDocument(query) ? document.Content : default);
            if (!evaluator.Matches(query.Predicate, row)) { return; }
            RetainSource(row, sources, evaluator.Memory);
            sources.Charge(128L);
            matches.Add(row with { Content = json.RootElement.Clone() });
        }
    }
}
