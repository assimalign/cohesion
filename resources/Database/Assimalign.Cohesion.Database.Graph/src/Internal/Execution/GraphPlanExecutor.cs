using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    internal static async ValueTask<DatabaseResult> ExecuteAsync(GraphDatabase database, GraphOperation operation,
        GqlQueryStatement statement, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token, bool paths = false, bool scalarsOnly = false,
        GraphStatement? shared = null)
    {
        operation.EnsureActive();
        var error = statement.FirstError;
        if (error is not null)
        {
            if (error.Code == GraphStatementTooComplex.ParserCode) { throw GraphStatementTooComplex.FromParse(error); }
            throw new DatabaseParseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphQueryRequestFromGqlDatabaseParse, error.Code, error.Message), statement.Diagnostics);
        }
        if (statement.GqlExpression.Composite is not null)
        {
            var composite = new GraphPlanner(database, operation.Context.Snapshot).PlanComposite(statement.GqlExpression, parameters, paths, token, shared);
            return await ExecuteCompositeAsync(database, operation, composite, token, paths, scalarsOnly).ConfigureAwait(false);
        }
        if (paths && statement.GqlExpression.CatalogSurface is not null)
        { throw new GraphPlanningException("CG05001", ErrorMessages.PathProjectionRequired, statement.GqlExpression.Location); }
        if (statement.GqlExpression.CatalogSurface is { } surface)
        {
            // Catalog requests have no parameter operands, but the shared contract still rejects
            // ambiguous normalized keys, including unused ones, on every execution.
            ParameterBindings.Normalize(parameters, name => new GraphPlanningException("CG01014",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ParameterCollision, name), statement.GqlExpression.Location), GraphCompositeValues.ValidateParameterTypes);
            return GraphCatalogIntrospection.Execute(database, operation, statement.GqlExpression, surface, token);
        }
        var plan = new GraphPlanner(database, operation.Context.Snapshot).Plan(statement.GqlExpression, parameters, paths, token, shared);
        parameters = plan.Parameters;
        // Validate result shape before locking a writer, expanding a MATCH or applying mutations.
        long headerLength = 4;
        foreach (var projection in plan.Projections) { headerLength += 5L + System.Text.Encoding.UTF8.GetByteCount(projection.Name); }
        if (headerLength > GraphValueCodec.MaxPayloadLength)
        { throw new GraphPlanningException("CG02013", ErrorMessages.CompositeLimit, plan.Query.Location); }
        if (scalarsOnly && plan.Projections.Any(projection => projection.Kind != GraphProjectionKind.Scalar && !projection.MayBeComposite))
        { throw new GraphPlanningException("CG05001", ErrorMessages.ExecuteScalarRequired, plan.Query.Location); }
        if (plan.Writes)
        {
            try { await database.LockWriterAsync(operation, token).ConfigureAwait(false); }
            catch (TransactionAbortedException) when (GraphPlanner.ContainsMerge(plan))
            {
                // MERGE also waits here before its first stage and lazy tracker exist.
                database.Coordinator.LockManager.ReleaseAll(operation.Context.Sequence);
                operation.EnsureMergeActive();
                throw;
            }
            // Bindings have already been normalized and snapshotted. Re-normalizing would strip
            // another sigil from an unused key such as "$$unused" and can invent a collision.
            var writing = new GraphPlanner(database, operation.Context.Snapshot);
            plan = shared is null ? writing.PlanBody(statement.GqlExpression, plan.Parameters, paths, token)
                : writing.PlanShared(statement.GqlExpression, plan.Parameters, paths, token, shared).Plan!;
        }
        operation.FunctionBindings = plan.FunctionBindings;
        operation.FunctionCancellation = token;
        if (!plan.Writes)
        {
            return await ExecuteReadAsync(database, operation, plan, parameters, token,
                paths, scalarsOnly).ConfigureAwait(false);
        }
        var budget = operation.QueryBudget ??= new ExpansionBudget();
        using var executionMemory = budget.Memory.Reserve(512);
        budget.Memory.Bind(plan.Parameters);
        using var table = new GraphWriteTable(budget, token);
        using var layoutMemory = new GraphMemoryOwner(budget.Memory);
        var layout = new GraphBindingLayout(layoutMemory);
        using var effects = HasWritingCall(plan) ? new GraphCallEffects(budget) : null;
        long affected = await RunWritingStagesAsync(database, operation, plan, table, layout, budget, token).ConfigureAwait(false);
        affected += effects?.ChangedCount ?? 0;
        affected += await operation.Updates.PublishAsync(token).ConfigureAwait(false);
        if (plan.Projections.Count == 0) { return new GraphMutationResult(affected, plan.Warnings); }
        return await ProjectResultAsync(database, operation, plan, StreamBindingsAsync(table.Bindings, token),
            parameters, token, paths, scalarsOnly, affected).ConfigureAwait(false);
    }

    private static bool HasWritingCall(GraphPlan plan)
    {
        for (int i = 0; i < plan.Stages.Count; i++)
        { if (plan.Stages[i] is GraphCallStagePlan { Inner.Writes: true }) { return true; } }
        return false;
    }

    private static async ValueTask<long> RunWritingStagesAsync(GraphDatabase database, GraphOperation operation,
        GraphPlan plan, GraphWriteTable table, GraphBindingLayout layout, ExpansionBudget budget, CancellationToken token,
        IReadOnlyDictionary<string, object?>? imports = null)
    {
        var parameters = plan.Parameters;
        long affected = 0;
        // The stages that only read since the last complete table. They pass on one row at a time, as in a statement
        // without a write, so a LIMIT stops them. Their result is complete before the next stage writes.
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>>? reading = null;
        for (int stageIndex = 0; stageIndex < plan.Stages.Count; stageIndex++)
        {
            token.ThrowIfCancellationRequested();
            operation.EnsureActive();
            var current = plan.Stages[stageIndex];
            var stage = current.Stage;
            var stagePlan = current.Plan;
            if (reading is not null && !ReadsRowByRow(plan.Stages, stageIndex))
            {
                await table.ReplaceAsync(budget, token, reading).ConfigureAwait(false);
                reading = null;
            }
            switch (stage)
            {
                case GqlCompositeStage when current is GraphCompositeStagePlan composite:
                    var rows = StreamCompositeBindingsAsync(database, operation, composite.Composite,
                        StreamBindingsAsync(table.Bindings, token), token, imports);
                    await table.ReplaceAsync(budget, token, imports is null ? rows : RestoreCallImportsAsync(rows, imports, layout, budget, token)).ConfigureAwait(false);
                    break;
                case GqlMatchStage:
                    foreach (var clause in stagePlan.MatchClauses)
                    { reading = StreamMatchClauseAsync(database, operation, clause, reading ?? table.DrainAsync(token), layout, budget, parameters, token); }
                    break;
                case GqlCallStage when current is GraphCallStagePlan { Inner.Writes: false } readingCall:
                    reading = StreamCallAsync(database, operation, readingCall, reading ?? table.DrainAsync(token), layout, budget, token);
                    break;
                case GqlCallStage:
                    var call = (GraphCallStagePlan)current;
                    var callCount = new System.Runtime.CompilerServices.StrongBox<long>();
                    await table.ReplaceAsync(budget, token, StreamCallAsync(database, operation, call, StreamBindingsAsync(table.Bindings, token),
                        layout, budget, token, callCount)).ConfigureAwait(false);
                    affected += callCount.Value;
                    break;
                case GqlLetStage or GqlFilterStage or GqlForStage:
                    reading = StreamStageAsync(current, reading ?? table.DrainAsync(token), layout, budget, operation, parameters, token);
                    break;
                case GqlMergeStage merge:
                    // Capturing affected in a callback allocates a closure for ordinary queries too.
                    var mergeCount = new System.Runtime.CompilerServices.StrongBox<long>();
                    await table.ReplaceAsync(budget, token, StreamMergeAsync(database, operation, merge,
                        stagePlan.MatchClauses[0].Paths[0], table.Bindings, budget, parameters,
                        mergeCount, token, writerLockHeld: imports is not null)).ConfigureAwait(false);
                    affected += mergeCount.Value;
                    operation.Updates.RefreshMergeBindings(table.Bindings, token, table.Memory);
                    break;
                case GqlInsertStage insertion:
                    foreach (var binding in table.Bindings)
                    {
                        token.ThrowIfCancellationRequested();
                        table.Memory?.ReleaseValue(binding);
                        foreach (var path in insertion.Paths)
                        { affected += await CreateAsync(database, operation, path, binding, parameters, insertion.Location, token).ConfigureAwait(false); }
                        table.Memory?.RetainValue(binding, token);
                    }
                    break;
                case GqlDeleteStage deletion:
                    affected += await DeleteAsync(database, operation, deletion, table.Bindings, token, table.Memory).ConfigureAwait(false);
                    break;
                case GqlSetStage or GqlRemoveStage:
                    await operation.Updates.ApplyAsync(stage, table.Bindings, parameters, token, table.Memory).ConfigureAwait(false);
                    break;
                case GqlReturnStage projection when stageIndex != plan.Stages.Count - 1:
                    reading = StreamBoundaryAsync(stagePlan, projection, reading ?? table.DrainAsync(token), layout, budget, operation, parameters, token, imports);
                    // Groups, a sort and the values that DISTINCT has seen stay in memory until their stage ends.
                    if (stagePlan.Grouping is not null || stagePlan.Distinct is not null || stagePlan.SortPage is { Keys.Count: > 0 })
                    {
                        await table.ReplaceAsync(budget, token, reading).ConfigureAwait(false);
                        reading = null;
                    }
                    break;
                case GqlNextStage when plan.Stages[stageIndex - 1].Stage is not (GqlReturnStage or GqlCompositeStage):
                    await table.ReplaceAsync(budget, token, imports is null ? SeedBindingAsync(layout, budget, token) :
                        RestoreCallImportsAsync(SeedBindingAsync(layout, budget, token), imports, layout, budget, token)).ConfigureAwait(false);
                    break;
            }
        }
        if (reading is not null) { await table.ReplaceAsync(budget, token, reading).ConfigureAwait(false); }
        return affected;

        static bool ReadsRowByRow(IReadOnlyList<GraphStagePlan> stages, int index)
            => stages[index] is GraphCallStagePlan { Inner.Writes: false } ||
                stages[index].Stage is GqlMatchStage or GqlLetStage or GqlFilterStage or GqlForStage or GqlReturnStage ||
                stages[index].Stage is GqlNextStage && stages[index - 1].Stage is GqlReturnStage or GqlCompositeStage;
    }

    internal static async ValueTask<long> DeleteAsync(GraphDatabase database, GraphOperation operation, GqlDeleteStage deletion,
        List<Dictionary<string, object?>> bindings, CancellationToken token, GraphMemoryOwner? bindingMemory = null)
    {
        // Validate every target before deleting anything, including carried runtime values.
        var relationships = new HashSet<GraphRelationshipId>();
        var nodes = new HashSet<GraphNodeId>();
        foreach (var binding in bindings)
        {
            token.ThrowIfCancellationRequested();
            foreach (string variable in deletion.Variables)
            {
                if (!binding.TryGetValue(variable, out var value))
                { throw new GraphPlanningException("CG02013", ErrorMessages.EntityBindingRequired, deletion.Location); }
                if (value is GraphNode node) { nodes.Add(node.Id); }
                else if (value is GraphRelationship relationship) { relationships.Add(relationship.Id); }
                else if (value is not null)
                { throw new GraphPlanningException("CG02013", ErrorMessages.EntityBindingRequired, deletion.Location); }
            }
        }
        long affected = 0;
        // Delete relationships first, so explicit DELETE r,a can remove a connected node.
        foreach (var id in relationships)
        {
            if (operation.Updates.FindRelationship(id.Value) is not null) { affected++; }
            else if (operation.QueryBudget?.CallEffects is not null) { continue; }
            if (!operation.Updates.IsCreated(false, id.Value))
            {
                if (database.Store.HasSearchIndexes)
                { await database.Store.DeleteRelationshipAsync(id.Value, operation.Context, token, operation.EnsureQueryBudget().Consume, operation.Updates.Charge).ConfigureAwait(false); }
                else { await database.Store.DeleteRelationshipAsync(id.Value, operation.Context, token, visit: null, reserve: null).ConfigureAwait(false); }
            }
            operation.Updates.DeletedRelationship(id.Value);
        }
        foreach (var id in nodes)
        {
            if (operation.Updates.FindNode(id.Value) is not null) { affected++; }
            else if (operation.QueryBudget?.CallEffects is not null) { continue; }
            var incident = await operation.Updates.GetIncidentAsync(id.Value, token).ConfigureAwait(false);
            if (!deletion.Detach && incident.Any(edge => operation.Updates.IsCreated(false, edge.Id)))
            { throw new InvalidOperationException(ErrorMessages.ConnectedNodeDeletion); }
            foreach (var edge in incident) { operation.Updates.DeletedRelationship(edge.Id); }
            if (!operation.Updates.IsCreated(true, id.Value))
            {
                if (database.Store.HasBudgetedIndexes)
                { await database.Store.DeleteNodeAsync(id.Value, deletion.Detach, operation.Context, token, operation.EnsureQueryBudget().Consume, operation.Updates.Charge).ConfigureAwait(false); }
                else { await database.Store.DeleteNodeAsync(id.Value, deletion.Detach, operation.Context, token, visit: null, reserve: null).ConfigureAwait(false); }
            }
            operation.Updates.DeletedNode(id.Value);
        }
        foreach (var binding in bindings)
        {
            bindingMemory?.ReleaseValue(binding);
            foreach (string variable in deletion.Variables) { binding.Remove(variable); }
            bindingMemory?.RetainValue(binding, token);
        }
        return affected;
    }

    private sealed record MatchCandidate(Dictionary<string, object?> Bindings, DeferredProperty? Deferred);
    private sealed record DeferredProperty(GqlExpression Expression, object? Value, bool Exists, DeferredProperty? Previous);

    private static DeferredProperty? DeferProperties(IReadOnlyDictionary<string, GqlExpression> expected,
        IReadOnlyDictionary<string, object?> actual, IReadOnlyDictionary<string, object?> bindings, DeferredProperty? deferred, GraphCorrelatedBindings? correlated)
    {
        foreach (var property in expected)
        {
            if (!GraphValueExpressions.ReferencesUnbound(property.Value, bindings, correlated)) { continue; }
            bool exists = actual.TryGetValue(property.Key, out var value);
            deferred = new DeferredProperty(property.Value, value, exists, deferred);
        }
        return deferred;
    }

    private static bool DeferredPropertiesMatch(MatchCandidate candidate, GraphEvaluationContext context, IReadOnlyDictionary<string, object?>? parameters)
    {
        for (var property = candidate.Deferred; property is not null; property = property.Previous)
        {
            if (!property.Exists || !PropertyMatches(
                GraphExpressionEvaluator.PropertyScalar(property.Expression, candidate.Bindings, context, parameters), property.Value)) { return false; }
        }
        return true;
    }

    internal static async ValueTask MatchAsync(GraphDatabase database, GraphOperation operation, GraphPathPlan plan,
        Dictionary<string, object?> input, List<Dictionary<string, object?>> output, ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        await foreach (var match in MatchCoreStreamAsync(database, operation, plan, input, budget, parameters, token).ConfigureAwait(false))
        { output.Add(new Dictionary<string, object?>(match.Bindings, StringComparer.Ordinal)); }
    }

    private static GraphPath ProjectRelationship(GraphDatabase database, GraphOperation operation, GraphRelationship relationship)
    {
        // Resolve the bound relationship's endpoints in the same statement snapshot, including anonymous nodes.
        // This projects an engine entity binding directly; scalar projection rows are never involved.
        var snapshot = operation.Context.Snapshot;
        if (database.Store.FindNode(relationship.From.Value, snapshot) is not { } from ||
            database.Store.FindNode(relationship.To.Value, snapshot) is not { } to)
        { throw new GraphPlanningException("CG03003", ErrorMessages.ProjectRelationshipGraphPlanning); }
        return new GraphPath([GraphDatabase.Materialize(from), GraphDatabase.Materialize(to)], [relationship]);
    }

    private static bool AcceptNode(GqlNodePattern pattern, GraphNode node, Dictionary<string, object?> bindings, GraphEvaluationContext context, IReadOnlyDictionary<string, object?>? parameters, bool deferUnbound = false)
        => GraphLabelEvaluator.Accepts(pattern, node.Labels) && Accept(pattern.Variable, node, bindings) &&
            PropertiesMatch(pattern.Properties, node.Properties, bindings, context, parameters, deferUnbound);
    private static bool Accept(string? variable, object entity, Dictionary<string, object?> bindings)
    {
        if (variable is null) { return true; }
        if (bindings.TryGetValue(variable, out var existing))
        {
            return (existing, entity) switch
            { (GraphNode a, GraphNode b) => a.Id == b.Id, (GraphRelationship a, GraphRelationship b) => a.Id == b.Id, _ => false };
        }
        bindings.Add(variable, entity);
        return true;
    }
    private static bool PropertiesMatch(IReadOnlyDictionary<string, GqlExpression> expected, IReadOnlyDictionary<string, object?> actual, IReadOnlyDictionary<string, object?> bindings, GraphEvaluationContext context, IReadOnlyDictionary<string, object?>? parameters, bool deferUnbound = false)
    {
        if (expected.Count == 0) { return true; }
        foreach (var item in expected)
        {
            if (deferUnbound && GraphValueExpressions.ReferencesUnbound(item.Value, bindings, context.Operation?.FunctionBindings as GraphCorrelatedBindings)) { continue; }
            if (!actual.TryGetValue(item.Key, out var value) ||
                !PropertyMatches(GraphExpressionEvaluator.PropertyScalar(item.Value, bindings, context, parameters), value)) { return false; }
        }
        return true;
    }

    // A property map is a conjunction of `=`: NULL matches nothing, not even a stored NULL. Equal is the
    // equality of DISTINCT and grouping, which takes two NULLs as equal.
    private static bool PropertyMatches(object? expected, object? actual)
        => expected is not null && GraphExpressionEvaluator.Equal(expected, actual);

    private static async ValueTask<long> CreateAsync(GraphDatabase database, GraphOperation operation, GqlPathPattern path,
        Dictionary<string, object?> bindings, IReadOnlyDictionary<string, object?>? parameters, Location? location, CancellationToken token)
    {
        long affected = 0;
        _ = GraphPathShape.Create(path, creating: true);
        var nodes = new GraphNode[path.Nodes.Count];
        for (int i = 0; i < nodes.Length; i++)
        {
            var pattern = path.Nodes[i];
            if (pattern.Variable is { } variable && bindings.TryGetValue(variable, out var bound))
            {
                if (operation.QueryBudget?.CallEffects is not null) { bound = operation.Updates.Read(bound, location); }
                if (bound is not GraphNode node || !AcceptNode(pattern, node, bindings, operation.EvaluationContext, parameters))
                { throw new GraphPlanningException("CG03003", ErrorMessages.InsertEndpointInvalid); }
                nodes[i] = node;
            }
            else
            {
                nodes[i] = await operation.Updates.CreateNodeAsync(GraphLabelEvaluator.InsertLabels(pattern), EvaluateProperties(pattern.Properties, bindings, operation.EvaluationContext, parameters), token).ConfigureAwait(false);
                Accept(pattern.Variable, nodes[i], bindings);
                affected++;
            }
        }
        for (int i = 0; i < path.Relationships.Count; i++)
        {
            var pattern = path.Relationships[i];
            if (pattern.Variable is { } variable && bindings.ContainsKey(variable))
            { throw new GraphPlanningException("CG05001", ErrorMessages.PlanExecutorCreateAsyncGraphPlanning); }
            // The planner admits only Outgoing and Incoming here.
            bool outgoing = pattern.Direction == GqlPatternDirection.Outgoing;
            var relationship = await operation.Updates.CreateRelationshipAsync(nodes[outgoing ? i : i + 1],
                nodes[outgoing ? i + 1 : i], GraphLabelEvaluator.InsertType(pattern), EvaluateProperties(pattern.Properties, bindings, operation.EvaluationContext, parameters), token).ConfigureAwait(false);
            Accept(pattern.Variable, relationship, bindings);
            affected++;
        }
        return affected;
    }

    private static IReadOnlyDictionary<string, object?> EvaluateProperties(
        IReadOnlyDictionary<string, GqlExpression> properties, IReadOnlyDictionary<string, object?> bindings, GraphEvaluationContext context, IReadOnlyDictionary<string, object?>? parameters)
        => properties.ToDictionary(item => item.Key, item => GraphExpressionEvaluator.PropertyScalar(item.Value, bindings, context, parameters), StringComparer.Ordinal);

    [global::System.Diagnostics.DebuggerDisplay("ExpansionBudget")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphPlanExecutor.ExpansionBudget.DebugView))]
    internal sealed class ExpansionBudget
    {
        internal const int PhysicalLimit = 1_000_000;
        private long _physical;
        private long _viable;
        private int _candidates;
        private BudgetObservations? _observations;
        internal ExpansionBudget(long workLimit = PhysicalLimit, long memoryLimit = 256L * 1024 * 1024, GraphQueryMemoryPool? pool = null)
        {
            WorkLimit = workLimit;
            Memory = new(memoryLimit, pool);
        }
        internal GraphCallEffects? CallEffects
        {
            get => _observations?.CallEffects;
            set => (_observations ??= new()).CallEffects = value;
        }
        internal long WorkLimit { get; }
        internal GraphQueryMemory Memory { get; }
        internal long SelectorPairs
        { get => (_observations as SelectorObservations)?.Pairs ?? 0; set => ObserveSelector().Pairs = value; }
        internal long SelectorStates
        { get => (_observations as SelectorObservations)?.States ?? 0; set => ObserveSelector().States = value; }
        internal long SelectorCandidates
        { get => (_observations as SelectorObservations)?.Candidates ?? 0; set => ObserveSelector().Candidates = value; }
        internal long SelectorSelected
        { get => (_observations as SelectorObservations)?.Selected ?? 0; set => ObserveSelector().Selected = value; }
        internal long Consumed => _physical;
        // Observe every pending DFS state before it is popped, including parents and children.
        internal Action<int>? OnFrontier
        { get => _observations?.OnFrontier; init => (_observations ??= new()).OnFrontier = value; }
        // Sampling at each consumed candidate includes the bounded incident read buffers.
        internal Action<int>? OnCandidate
        { get => _observations?.OnCandidate; init => (_observations ??= new()).OnCandidate = value; }
        internal void VisitCandidate() => OnCandidate?.Invoke(++_candidates);
        internal long Physical => _physical;
        internal long Viable => _viable;
        internal void ConsumeViable() => _viable++;
        internal Action<int>? OnConsume
        { get => _observations?.OnConsume; init => (_observations ??= new()).OnConsume = value; }

        private SelectorObservations ObserveSelector()
        {
            if (_observations is SelectorObservations selector) { return selector; }
            selector = new SelectorObservations
            {
                OnFrontier = _observations?.OnFrontier, OnCandidate = _observations?.OnCandidate,
                OnConsume = _observations?.OnConsume, CallEffects = _observations?.CallEffects,
            };
            _observations = selector;
            return selector;
        }
        internal void EnsureAvailable()
        {
            if (_physical >= WorkLimit)
            { throw new GraphPlanningException("CG05004", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExpansionLimitExceeded, Physical, Viable, WorkLimit)); }
        }

        internal void Consume() => Consume(1);

        internal void Consume(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count == 0) { return; }
            // Match successive unit charges, including the first refused unit and saturation.
            bool refused = count > WorkLimit - _physical;
            long next = refused ? (WorkLimit == long.MaxValue ? long.MaxValue : WorkLimit + 1) : _physical + count;
            OnConsume?.Invoke((int)Math.Min(next, int.MaxValue));
            _physical = next;
            if (refused)
            { throw new GraphPlanningException("CG05004", string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExpansionLimitExceeded, Physical, Viable, WorkLimit)); }
        }

        private class BudgetObservations
        {
            public GraphCallEffects? CallEffects { get; set; }
            public Action<int>? OnFrontier { get; set; }
            public Action<int>? OnCandidate { get; set; }
            public Action<int>? OnConsume { get; set; }
        }

        private sealed class SelectorObservations : BudgetObservations
        {
            public long Pairs { get; set; }
            public long States { get; set; }
            public long Candidates { get; set; }
            public long Selected { get; set; }
        }

        private sealed class DebugView
        {
            public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphPlanExecutor.ExpansionBudget value)
            {
                _ = value;
            }
        }
    }
}
