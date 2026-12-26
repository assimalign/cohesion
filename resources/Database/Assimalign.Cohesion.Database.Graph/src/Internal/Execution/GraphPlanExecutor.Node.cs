using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    // A path of one node has no hop to come back to, so its search keeps no frontier and builds no state for a
    // candidate. One set of bindings serves all of them: a match lends it to the caller until the next advance.
    private static async IAsyncEnumerable<PathMatch> SearchNodeStreamAsync(
        GraphOperation operation, GraphPathPlan plan, GraphPathShape shape, Dictionary<string, object?> input,
        ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters,
        [EnumeratorCancellation] CancellationToken token, bool deferUnbound, GraphMatchFilter? filter)
    {
        token.ThrowIfCancellationRequested();
        operation.EnsureActive();
        var pattern = shape.Nodes[0][0];
        IAsyncEnumerable<StoredGraphNode> candidates;
        GraphNodeId? bound = null;
        if (pattern.Variable is { } known && input.TryGetValue(known, out var value))
        {
            if (value is null) { yield break; }
            if (value is not GraphNode entity) { throw new GraphPlanningException("CG02013", ErrorMessages.EntityBindingRequired); }
            bound = entity.Id;
            candidates = StreamBoundNodesAsync(operation.Updates.FindNode(entity.Id.Value) is { } stored ? [stored] : [], budget, token);
        }
        else
        {
            if (BindAnchor(operation, plan.Anchor, input, parameters) is not { } anchor) { yield break; }
            candidates = anchor.Value is GraphPointAnchor point
                ? StreamPointNodesAsync(StreamPointSeedsAsync(operation, anchor, point, shape, input, parameters, budget, token))
                : operation.Updates.StreamAnchorAsync(anchor, budget, token);
        }

        string? variable = bound is null ? pattern.Variable : null;
        string? path = plan.Pattern.Variable;
        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(448 + 80L * (input.Count + (variable is null ? 0 : 1)));
        var bindings = new Dictionary<string, object?>(input, StringComparer.Ordinal);
        await foreach (var candidate in candidates.ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            var node = GraphDatabase.Materialize(candidate);
            if (!GraphLabelEvaluator.Accepts(pattern, node.Labels) || bound is { } id && id != node.Id) { continue; }
            if (path is not null) { bindings.Remove(path); }
            if (variable is not null) { bindings[variable] = node; }
            if (!PropertiesMatch(pattern.Properties, node.Properties, bindings, operation.EvaluationContext, parameters, deferUnbound: true)) { continue; }
            bool late = false;
            if (pattern.Predicate is { } predicate)
            {
                late = GraphValueExpressions.ReferencesUnbound(predicate, bindings);
                if (!late && !PredicateMatches(predicate, bindings, operation, parameters)) { continue; }
            }
            if (filter is not null && variable is not null && !filter.AcceptsElement(variable, bindings)) { continue; }

            long bytes = GraphValueMemory.Node(node, token) + (path is null ? 0 : 256);
            memory.Add(bytes);
            try
            {
                if (path is not null) { bindings.Add(path, new GraphPath([node], [])); }
                // What the first pass left out can name the path, or has to fail when nothing binds its variable.
                if (pattern.Properties.Count > 0 && (path is not null || !deferUnbound) &&
                    !PropertiesMatch(pattern.Properties, node.Properties, bindings, operation.EvaluationContext, parameters, deferUnbound)) { continue; }
                if (late && !PredicateMatches(pattern.Predicate!, bindings, operation, parameters) ||
                    !PrefiltersMatch(shape, bindings, operation, parameters)) { continue; }
                yield return new PathMatch(bindings, pattern.Properties.Count == 0 ? null
                    : new MatchedProperties(pattern.Properties, node.Properties, null));
            }
            finally { memory.Release(bytes); }
        }
    }

    private static bool PrefiltersMatch(GraphPathShape shape, IReadOnlyDictionary<string, object?> bindings,
        GraphOperation operation, IReadOnlyDictionary<string, object?>? parameters)
    {
        for (int i = 0; i < shape.Prefilters.Count; i++)
        { if (!PredicateMatches(shape.Prefilters[i].Predicate, bindings, operation, parameters)) { return false; } }
        return true;
    }

    private static async IAsyncEnumerable<StoredGraphNode> StreamPointNodesAsync(
        IAsyncEnumerable<(StoredGraphNode Node, StoredGraphRelationship? Edge)> seeds)
    {
        await foreach (var seed in seeds.ConfigureAwait(false)) { yield return seed.Node; }
    }
}
