using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    private static async ValueTask<List<SearchHit>> SearchVectorAsync(GraphDatabase database, GraphOperation operation,
        GraphSearchPlan plan, object? value, IReadOnlyDictionary<string, object?> binding,
        GraphBindingLayout layout, IReadOnlyDictionary<string, object?>? parameters,
        ExpansionBudget budget, GraphMemoryOwner memory, CancellationToken token)
    {
        if (value is null) { return []; }
        var search = plan.Search;
        var metadata = plan.Index;
        var query = GraphVectors.Query(value, metadata, operation.EvaluationContext);
        int k = plan.Limit!.Value;
        if (k == 0) { return []; }

        var store = database.Store;
        var snapshot = operation.Context.Snapshot;
        var index = store.FindVectorIndex(metadata.Name, snapshot)
            ?? throw new GraphPlanningException("CG01026", ErrorMessages.VectorIndexUnavailable, search.Query.Location);
        var metric = GraphVectors.Metric(metadata);
        var pattern = plan.Match.Clause.Paths[0];
        bool checkEndpoints = plan.HasEndpointLabels;
        memory.Add(1024L + 96L * k + 4L * query.Dimension);
        var best = new PriorityQueue<SearchHit, (double Score, ulong ReverseId)>(k);

        // HnswScan resumes after each ranked batch. Test the actual version before counting
        // it toward k. Keep reading equal scores because references order slots, not ids.
        int visits = store.VectorVisitLimit;
        budget.Consume(visits);
        const int scanBytes = 2 * 1024 * 1024;
        bool exact;
        using (budget.Memory.Reserve(scanBytes))
        {
            await using var scan = index.OpenScan(snapshot, query, visits, scanBytes, cancellationToken: token);
            bool pageComplete = false;
            while (!pageComplete)
            {
                var batch = await scan.ReadBatchAsync(64, token).ConfigureAwait(false);
                if (batch.IsEmpty) { break; }
                foreach (var match in batch.Span)
                {
                    token.ThrowIfCancellationRequested();
                    budget.Consume();
                    double score = GraphVectors.Score(metric, match.Distance);
                    if (best.Count == k && score < best.Peek().Score) { pageComplete = true; break; }
                    if (store.PostingElement(match.EntryReference, snapshot) is { } record &&
                        GraphVectors.Member(metadata, record) is not null && Qualifies(record))
                    { Offer(new(record.Id, match.EntryReference, score)); }
                }
            }
            // Strict ordering can also discard late discoveries on an exhausted scan.
            // A bound in the middle of a score tie cannot settle the id order either.
            exact = !pageComplete && (scan.StoppedAtBound || best.Count < k);
        }

        if (exact)
        {
            best.Clear();
            bool relationship = metadata.ElementKind == GraphIndexElementKind.Relationship;
            string owner = relationship
                ? database.Catalog.FindRelationshipType(metadata.DefinitionIds[0], snapshot)!.Value.Name
                : database.Catalog.FindLabel(metadata.DefinitionIds[0], snapshot)!.Value.Name;
            foreach (var (record, location) in store.VectorElements(owner, relationship, snapshot, budget.Consume, memory.Add, token))
            {
                if (GraphVectors.Member(metadata, record) is not { } vector || !Qualifies(record)) { continue; }
                budget.Consume(query.Dimension);
                Offer(new(record.Id, location, GraphVectors.Score(metric, query, vector)));
            }
        }

        var hits = new List<SearchHit>(best.Count);
        while (best.TryDequeue(out var hit, out _)) { hits.Add(hit); }
        hits.Reverse();
        return hits;

        void Offer(SearchHit hit)
        {
            var priority = (hit.Score, ulong.MaxValue - hit.Id);
            if (best.Count < k) { best.Enqueue(hit, priority); }
            else { best.EnqueueDequeue(hit, priority); }
        }

        bool Qualifies(GraphRecord record)
        {
            if (checkEndpoints)
            {
                // One qualifying orientation admits the relationship. Expand all matching
                // orientations only after selecting the page of distinct elements.
                using var matches = BindSearchElement(store, snapshot, pattern, record, binding, layout, budget).GetEnumerator();
                return matches.MoveNext() && PassesPredicate(matches.Current);
            }
            if (record.Node is { } node
                ? !GraphLabelEvaluator.Accepts(pattern.Nodes[0], node.Labels)
                : !GraphLabelEvaluator.Accepts(pattern.Relationships[0], record.Relationship!.Value.Type)) { return false; }
            if (search.Predicate is null) { return true; }
            var row = new GraphBindingRow(layout);
            object entity = record.Node is { } n ? GraphDatabase.Materialize(n) : GraphDatabase.Materialize(record.Relationship!.Value);
            row.Add(search.Variable, entity);
            return PassesPredicate(row);
        }

        bool PassesPredicate(GraphBindingRow row)
        {
            using var retained = new GraphMemoryOwner(budget.Memory);
            retained.Add(row.RetainedBytes);
            foreach (var item in row.Values) { retained.RetainValue(item, token); }
            return search.Predicate is not { } predicate ||
                GraphExpressionEvaluator.Boolean(GraphExpressionEvaluator.Evaluate(predicate, row,
                    operation.EvaluationContext, parameters), predicate) is true;
        }
    }
}
