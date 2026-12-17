using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Storage;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    private readonly record struct SearchHit(ulong Id, ulong Location, double Score);

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> StreamSearchAsync(GraphDatabase database,
        GraphOperation operation, GraphSearchPlan plan, IAsyncEnumerable<IReadOnlyDictionary<string, object?>> input,
        GraphBindingLayout layout, ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters,
        [EnumeratorCancellation] CancellationToken token)
    {
        var snapshot = operation.Context.Snapshot;
        var pattern = plan.Match.Clause.Paths[0];
        var search = plan.Search;
        await foreach (var binding in input.ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            using var memory = new GraphMemoryOwner(budget.Memory);
            var query = GraphExpressionEvaluator.Evaluate(search.Query, binding, operation.EvaluationContext, parameters);
            var hits = search.Kind switch
            {
                GqlSearchIndexKind.Vector => await SearchVectorAsync(database, operation, plan, query, binding, layout, parameters,
                    budget, memory, token).ConfigureAwait(false),
                GqlSearchIndexKind.FullText => await SearchFullTextAsync(database.Store, snapshot, plan, query, budget, memory, token).ConfigureAwait(false),
                _ => throw new GraphPlanningException("CK00001", ErrorMessages.SearchPattern, search.Query.Location),
            };

            // Expand the selected elements into orientations before applying the outer WHERE.
            int count = Math.Min(hits.Count, plan.Limit ?? int.MaxValue);
            for (int i = 0; i < count && !plan.Empty; i++)
            {
                token.ThrowIfCancellationRequested();
                var hit = hits[i];
                if (database.Store.PostingElement(hit.Location, snapshot) is not { } record || record.Id != hit.Id) { continue; }
                foreach (var row in BindSearchElement(database.Store, snapshot, pattern, record, binding, layout, budget))
                {
                    if (search.Score is not null) { row.Add(search.Score, hit.Score); }
                    using var retained = new GraphMemoryOwner(budget.Memory);
                    retained.Add(row.RetainedBytes);
                    foreach (var value in row.Values) { retained.RetainValue(value, token); }
                    if (plan.Predicate is null || GraphExpressionEvaluator.Boolean(GraphExpressionEvaluator.Evaluate(
                        plan.Predicate, row, operation.EvaluationContext, parameters), plan.Predicate) is true)
                    { yield return row; }
                }
            }
        }
    }

    private static IEnumerable<GraphBindingRow> BindSearchElement(GraphStore store, TransactionSnapshot snapshot,
        GqlPathPattern path, GraphRecord record, IReadOnlyDictionary<string, object?> input, GraphBindingLayout layout, ExpansionBudget budget)
    {
        if (record.Node is { } node)
        {
            if (GraphLabelEvaluator.Accepts(path.Nodes[0], node.Labels))
            {
                var row = new GraphBindingRow(layout, input);
                row.Add(path.Nodes[0].Variable!, GraphDatabase.Materialize(node));
                yield return row;
            }
            yield break;
        }

        var pattern = path.Relationships[0];
        if (record.Relationship is not { } edge || !GraphLabelEvaluator.Accepts(pattern, edge.Type)) { yield break; }
        int orientations = edge.SourceId != edge.TargetId &&
            pattern.Direction is GqlPatternDirection.Undirected or GqlPatternDirection.LeftOrRight ? 2 : 1;
        for (int direction = 0; direction < orientations; direction++)
        {
            bool reverse = direction == 1 || pattern.Direction == GqlPatternDirection.Incoming;
            var row = new GraphBindingRow(layout, input);
            if (!Endpoint(path.Nodes[0], reverse ? edge.TargetId : edge.SourceId, row) ||
                !Endpoint(path.Nodes[1], reverse ? edge.SourceId : edge.TargetId, row)) { continue; }
            row.Add(pattern.Variable!, GraphDatabase.Materialize(edge));
            yield return row;
        }

        bool Endpoint(GqlNodePattern endpoint, ulong id, GraphBindingRow row)
        {
            budget.Consume();
            if (store.FindNode(id, snapshot) is not { } node || !GraphLabelEvaluator.Accepts(endpoint, node.Labels)) { return false; }
            if (endpoint.Variable is not { } name) { return true; }
            if (row.TryGetValue(name, out var bound)) { return bound is GraphNode other && other.Id.Value == id; }
            row.Add(name, GraphDatabase.Materialize(node));
            return true;
        }
    }

    private static async ValueTask<List<SearchHit>> SearchFullTextAsync(GraphStore store, TransactionSnapshot snapshot,
        GraphSearchPlan plan, object? value, ExpansionBudget budget, GraphMemoryOwner memory, CancellationToken token)
    {
        var location = plan.Search.Query.Location;
        if (value is null) { return []; }
        if (value is not string text) { throw new GraphPlanningException("CG02013", ErrorMessages.SearchType, location); }
        var index = store.FindPostings(plan.Index.Name, snapshot)
            ?? throw new GraphPlanningException("CG01026", ErrorMessages.FullTextUnavailable, location);
        memory.Add(1024L + 128L * text.Length);
        foreach (var rune in text.EnumerateRunes()) { budget.Consume(); }
        try
        {
            var query = TextQuery.ParseLucene(GraphDatabase.Analyzer(plan.Index.Analyzer), text);
            if (query.Root.Kind == TextQueryKind.Empty || plan.Limit == 0) { return []; }
            if (plan.Index.Properties.Count > 1)
            { query = ExpandFields(query.Root, plan.Index.Properties.Count, budget, memory, token); }

            // Reference order is physical. A physical top-k can discard the
            // smallest element id in a tie, so count and rank every visible hit.
            long available = budget.Memory.Limit - budget.Memory.RetainedBytes;
            if (available <= 0) { throw new GraphPlanningException("CG05020", ErrorMessages.SearchBound, location); }
            int count = 0;
            using (budget.Memory.Reserve(available))
            {
                await using var scan = index.OpenScan(snapshot, query, int.MaxValue, available, cancellationToken: token);
                while (await scan.MoveNextAsync(token).ConfigureAwait(false)) { budget.Consume(); count++; }
                if (scan.StoppedAtBound) { throw new GraphPlanningException("CG05020", ErrorMessages.SearchBound, location); }
            }
            PostingMatch[] matches;
            using (budget.Memory.Reserve(available))
            {
                var result = index.FindTopK(snapshot, query, count, int.MaxValue, available, cancellationToken: token);
                if (result.StoppedAtBound) { throw new GraphPlanningException("CG05020", ErrorMessages.SearchBound, location); }
                matches = result.Matches;
            }
            memory.Add(128L + 48L * matches.Length);
            var hits = new List<SearchHit>(matches.Length);
            foreach (var match in matches)
            {
                token.ThrowIfCancellationRequested();
                budget.Consume();
                if (store.PostingElement(match.EntryReference, snapshot) is { } element)
                { hits.Add(new(element.Id, match.EntryReference, match.Rank)); }
            }
            hits.Sort(static (left, right) =>
            {
                int order = right.Score.CompareTo(left.Score);
                return order != 0 ? order : left.Id.CompareTo(right.Id);
            });
            return hits;
        }
        catch (TextException error)
        {
            throw new GraphPlanningException("CG02018", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SearchQuery, error.Message), location, error);
        }
        catch (IndexException error) when (error.Message.StartsWith("CK06103", StringComparison.Ordinal))
        { throw new GraphPlanningException("CG02019", ErrorMessages.SearchExpansion, location, error); }
    }

    // Expand a whole phrase within each field. Boolean clauses can match
    // different fields. The explicit stack also handles flat, deep OR chains.
    private static TextQuery ExpandFields(TextQueryNode root, int fields, ExpansionBudget budget,
        GraphMemoryOwner memory, CancellationToken token)
    {
        var pending = new Stack<(TextQueryNode Node, int Field, bool Combine)>();
        var values = new Stack<TextQueryNode>();
        pending.Push((root, -1, false));
        while (pending.TryPop(out var task))
        {
            token.ThrowIfCancellationRequested();
            budget.Consume();
            var (node, field, combine) = task;
            if (field < 0 && node.Kind is TextQueryKind.Operand or TextQueryKind.Phrase)
            {
                if (!combine)
                {
                    memory.Add(256L * fields);
                    pending.Push((node, field, true));
                    for (int i = fields - 1; i >= 0; i--) { pending.Push((node, i, false)); }
                }
                else
                {
                    var result = values.Pop();
                    for (int i = 1; i < fields; i++) { result = TextQueryNode.Create(TextQueryKind.Or, values.Pop(), result); }
                    values.Push(result);
                }
            }
            else if (node.Kind == TextQueryKind.Operand)
            {
                memory.Add(192L + 2L * node.Text!.Length);
                values.Push(TextQueryNode.Create(GraphDatabase.FieldTerm(fields, field, node.Text), node.Weights, node.IsPrefix));
            }
            else if (combine)
            {
                var right = node.Right is null ? null : values.Pop();
                values.Push(TextQueryNode.Create(node.Kind, values.Pop(), right, node.Kind == TextQueryKind.Phrase ? node.Distance : 1));
            }
            else
            {
                memory.Add(256L);
                pending.Push((node, field, true));
                if (node.Right is not null) { pending.Push((node.Right, field, false)); }
                pending.Push((node.Left!, field, false));
            }
        }
        return TextQuery.Create(values.Pop());
    }
}
