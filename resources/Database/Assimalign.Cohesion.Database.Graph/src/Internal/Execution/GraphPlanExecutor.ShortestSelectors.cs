using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static partial class GraphPlanExecutor
{
    // A pattern whose hops can be judged one at a time, as the states between its hops. One repetition counts its
    // hops against the minimum, so its states are the positions in its body; any other pattern has a state for each
    // iteration.
    // Shared: no hop reads the end of the path. OneState: a sequence of hops leads through one sequence of states.
    private sealed record LocalPathSearch(IReadOnlyList<LocalPathState> States, int Minimum, int Maximum, bool Bounded, bool Shared, bool OneState);

    private sealed record LocalPathState
    {
        public List<LocalPathStep> Steps { get; } = [];
        public List<(IReadOnlyList<GqlNodePattern> Nodes, int Next)> Skips { get; } = [];
        public bool Accepts { get; set; }
    }

    private sealed record LocalPathStep(GqlRelationshipPattern Edge, IReadOnlyList<GqlNodePattern> From, IReadOnlyList<GqlNodePattern> To, int Next);

    private readonly record struct LocalPathVertex(ulong Node, int State);

    private readonly record struct LocalPathHop(ulong Edge, LocalPathVertex Vertex);

    // A node in a state, as the search from a start met it: its distance, the hop that met it and every hop into it.
    private sealed record LocalPathVisit(int Distance, LocalPathHop First, IReadOnlyList<LocalPathStep> Steps)
    {
        public List<LocalPathHop> Incoming { get; } = [];
    }

    // One search from a start node. Its targets share it, unless a hop reads the target.
    private sealed record LocalPathGraph(LocalPathSearch Search, ulong Start, Dictionary<string, object?> Bindings,
        GraphIncidentDirection Direction, IReadOnlyCollection<Guid>? Types, GraphMemoryOwner Memory)
    {
        public Dictionary<LocalPathVertex, LocalPathVisit> Visits { get; } = [];
        public Queue<LocalPathVertex> Pending { get; } = [];

        // The vertices of a node where a path may end, nearest first.
        public Dictionary<ulong, List<LocalPathVertex>> Ends { get; } = [];
    }

    // Null when a path predicate, or a hop that reads another hop, needs the whole path.
    private static LocalPathSearch? LocalSearch(GraphPathShape shape, Dictionary<string, object?> input,
        GraphMemoryOwner memory, CancellationToken token)
    {
        if (shape.PathPrefilterCount != 0 || shape.Segments.Count == 0 || shape.Bound == 0 && !shape.HasUnboundedQuantifier) { return null; }
        memory.Add(512 + 160L * (input.Count + shape.Bindings().Count()));
        var states = new List<LocalPathState>();
        int current = State();
        int minimum = 0, maximum = shape.HasUnboundedQuantifier ? 64 : (int)shape.Bound;
        if (shape.Segments is [{ Quantifier: { } repeated } only])
        {
            Repeat(only.Body, current, current);
            minimum = repeated.Min * states.Count;
        }
        else
        {
            for (int i = 0; i < shape.Segments.Count; i++)
            {
                var segment = shape.Segments[i];
                if (segment.Quantifier is not { } quantifier)
                {
                    int next = State();
                    states[current].Steps.Add(new LocalPathStep(segment.Body.Edge!, shape.Nodes[i], shape.Nodes[i + 1], next));
                    current = next;
                    continue;
                }
                for (int count = 0; count < quantifier.Min; count++) { current = Repeat(segment.Body, current, State()); }
                // The hops of a fixed neighbor check the node between them. Two repetitions leave it to the state.
                bool between = i + 1 < shape.Segments.Count && shape.Segments[i + 1].Quantifier is not null;
                int exit = State();
                if (quantifier.Max is not { } last) { Repeat(segment.Body, current, current); }
                else
                {
                    for (int count = quantifier.Min; count < last; count++)
                    {
                        states[current].Skips.Add((between ? shape.Nodes[i + 1] : [], exit));
                        current = Repeat(segment.Body, current, State());
                    }
                }
                states[current].Skips.Add((between ? shape.Nodes[i + 1] : [], exit));
                current = exit;
            }
        }
        states[current].Accepts = true;

        // A value that a hop reads is known at the hop, or the path is judged as a whole.
        var start = Scope(input, shape.Nodes[0]);
        var ends = Scope(start, shape.Nodes[^1]);
        if (!shape.Nodes[0].Concat(shape.Nodes[^1]).All(node => Local(node.Properties, node.Predicate, ends))) { return null; }
        bool shared = true;
        foreach (var state in states)
        {
            token.ThrowIfCancellationRequested();
            foreach (var step in state.Steps)
            {
                if (!StepLocal(step, ends)) { return null; }
                shared = shared && StepLocal(step, start);
            }
            foreach (var skip in state.Skips)
            {
                if (!NodesLocal(skip.Nodes, Scope(ends, skip.Nodes))) { return null; }
                shared = shared && NodesLocal(skip.Nodes, Scope(start, skip.Nodes));
            }
        }
        return new LocalPathSearch(states, minimum, maximum, !shape.HasUnboundedQuantifier, shared,
            states.All(state => state.Skips.Count == 0));

        int State()
        {
            memory.Add(256);
            states.Add(new LocalPathState());
            return states.Count - 1;
        }
        int Repeat(GraphPathShape body, int from, int to)
        {
            if (body.Edge is { } edge) { states[from].Steps.Add(new LocalPathStep(edge, [], [], to)); return to; }
            for (int i = 0; i < body.Segments.Count; i++)
            {
                int next = i == body.Segments.Count - 1 ? to : State();
                states[from].Steps.Add(new LocalPathStep(body.Segments[i].Body.Edge!, body.Nodes[i], body.Nodes[i + 1], next));
                from = next;
            }
            return to;
        }
        static Dictionary<string, object?> Scope(Dictionary<string, object?> outer, IEnumerable<GqlNodePattern> nodes)
        {
            var scope = new Dictionary<string, object?>(outer, StringComparer.Ordinal);
            foreach (var node in nodes) { if (node.Variable is { } name) { scope[name] = null; } }
            return scope;
        }
        static bool StepLocal(LocalPathStep step, Dictionary<string, object?> outer)
        {
            var scope = Scope(outer, step.From.Concat(step.To));
            if (step.Edge.Variable is { } name) { scope[name] = null; }
            return NodesLocal(step.From, scope) && NodesLocal(step.To, scope) && Local(step.Edge.Properties, step.Edge.Predicate, scope);
        }
        static bool NodesLocal(IReadOnlyList<GqlNodePattern> nodes, Dictionary<string, object?> scope)
            => nodes.All(node => Local(node.Properties, node.Predicate, scope));
        static bool Local(IReadOnlyDictionary<string, GqlExpression> properties, GqlExpression? predicate, Dictionary<string, object?> scope)
            => properties.Values.All(value => !GraphValueExpressions.ReferencesUnbound(value, scope)) &&
                (predicate is null || !GraphValueExpressions.ReferencesUnbound(predicate, scope));
    }

    private static async IAsyncEnumerable<PathMatch> SelectLocalShortestAsync(GraphDatabase database,
        GraphOperation operation, GraphPathPlan plan, Dictionary<string, object?> input, LocalPathSearch local, LocalPathGraph? shared,
        StoredGraphNode start, StoredGraphNode target, GraphIncidentDirection direction, IReadOnlyCollection<Guid>? types, ExpansionBudget budget,
        IReadOnlyDictionary<string, object?>? parameters, [EnumeratorCancellation] CancellationToken token)
    {
        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(1024 + 80L * (input.Count + plan.Shape!.Bindings().Count()));
        var bindings = new Dictionary<string, object?>(input, StringComparer.Ordinal);
        var first = GraphDatabase.Materialize(start);
        var last = GraphDatabase.Materialize(target);
        memory.RetainValue(first, token); memory.RetainValue(last, token);
        if (!MayMatch(plan.Shape.Nodes[0], first, bindings, operation, parameters) ||
            !MayMatch(plan.Shape.Nodes[^1], last, bindings, operation, parameters)) { yield break; }

        var selection = plan.Selection!;
        var graph = shared ?? new LocalPathGraph(local, start.Id, bindings, direction, types, memory);
        bool one = selection.OnePath && local.OneState;
        await ExploreAsync(graph, target.Id, one, operation, budget, parameters, token).ConfigureAwait(false);
        if (!graph.Ends.TryGetValue(target.Id, out var ends)) { yield break; }
        var nearest = graph.Visits[ends[0]];
        int shortest = nearest.Distance;
        var back = new LocalPathBack(graph, target.Id, shortest, plan.Mode, memory);
        if (shortest > local.Maximum)
        {
            // Every walk is too long. One that the mode allows makes it an error, else the pair has no path.
            if (await GoesOnAsync(back, shortest - 1, 0, operation, budget, parameters, token).ConfigureAwait(false))
            { throw new GraphPlanningException("CG05004", ErrorMessages.PathHopLimitExceeded); }
            yield break;
        }
        if (one && shortest >= local.Minimum)
        {
            // The search met every vertex first over the smallest of its shortest paths.
            memory.Add(32L + 8L * shortest);
            var smallest = new ulong[shortest];
            for (var visit = nearest; visit.Distance > 0; visit = graph.Visits[visit.First.Vertex])
            { budget.Consume(); smallest[visit.Distance - 1] = visit.First.Edge; }
            await foreach (var match in SearchPathStreamAsync(database, operation, Replay(plan, start.Id, target.Id, smallest), input,
                budget, parameters, token).ConfigureAwait(false))
            {
                CountSelected(budget);
                yield return match;
                yield break;
            }
        }

        long remaining = selection.Count!.Value, spent = 0;
        for (int length = Math.Max(shortest, local.Minimum); length <= local.Maximum; length++)
        {
            if (!await ReadLengthAsync(back, length, spent, operation, budget, parameters, token).ConfigureAwait(false)) { yield break; }
            long before = budget.Consumed;
            bool found = false;
            foreach (var search in LengthSearches(plan, back, length, operation, budget, token))
            {
                await foreach (var match in SearchPathStreamAsync(database, operation, search, input, budget, parameters,
                    token).ConfigureAwait(false))
                {
                    CountSelected(budget);
                    found = true;
                    yield return match;
                    if (!selection.CountLengthGroups && --remaining == 0) { yield break; }
                    if (!local.OneState) { break; } // First source-ordered decomposition owns the bindings.
                }
            }
            spent += budget.Consumed - before;
            if (selection.CountLengthGroups && found && --remaining == 0) { yield break; }
            if (length == local.Maximum && !local.Bounded &&
                await GoesOnAsync(back, length, spent, operation, budget, parameters, token).ConfigureAwait(false))
            { throw new GraphPlanningException("CG05004", ErrorMessages.PathHopLimitExceeded); }
        }
    }

    private static void CountSelected(ExpansionBudget budget) { budget.Consume(2); budget.SelectorCandidates++; budget.SelectorSelected++; }

    // The hops that lead to one target, read back from it for one length after another.
    private sealed record LocalPathBack(LocalPathGraph Graph, ulong Target, int Shortest, GqlPathMode Mode, GraphMemoryOwner Memory)
    {
        public Dictionary<LocalPathVertex, List<LocalPathHop>> Forward { get; set; } = [];

        // For a longer length: the vertices from which exactly that many hops can lead to the target.
        public List<HashSet<LocalPathVertex>> Layers { get; } = [];
        public long Limit { get; set; } = long.MaxValue;
        public long Look { get; set; } = 1024;

        // Whether the target can follow after some hops of a path of that length. The hops of the shortest paths all do.
        public bool Leads(int length, int hops, LocalPathVertex vertex) => length == Shortest || Layers[length - hops].Contains(vertex);
    }

    // Reads the hops for one length. False: no path has this length or a longer one.
    private static async ValueTask<bool> ReadLengthAsync(LocalPathBack back, int length, long spent, GraphOperation operation,
        ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        if (length == back.Shortest)
        {
            await ExploreAsync(back.Graph, back.Target, false, operation, budget, parameters, token).ConfigureAwait(false);
            back.Forward = ReachBack(back.Graph, back.Target, back.Shortest, operation, budget, back.Memory, token);
            return true;
        }
        // For longer lengths (or an unmet minimum), exact walk reachability is
        // only a pruning condition: the mode still needs the full history.
        if (back.Layers.Count == 0)
        {
            await ExploreAsync(back.Graph, null, false, operation, budget, parameters, token).ConfigureAwait(false);
            back.Forward = ReachBack(back.Graph, back.Target, null, operation, budget, back.Memory, token);
            var ends = back.Graph.Ends[back.Target];
            back.Memory.Add(128 + 96L * ends.Count);
            back.Layers.Add([.. ends]);
            back.Limit = LongestPath(back.Forward, back.Mode, budget, back.Memory, token);
        }
        if (length > back.Limit) { return false; }
        while (back.Layers.Count <= length)
        {
            var next = new HashSet<LocalPathVertex>();
            back.Memory.Add(128);
            foreach (var vertex in back.Layers[^1])
            {
                foreach (var hop in back.Graph.Visits[vertex].Incoming)
                {
                    token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                    if (next.Contains(hop.Vertex)) { continue; }
                    back.Memory.Add(96); next.Add(hop.Vertex);
                }
            }
            back.Layers.Add(next);
            if (next.Count == 0) { return false; }
        }
        // A mode that forbids a repetition can run out of hops before that limit, although walks go on. A look
        // at the mode alone decides it, and costs no more than the lengths so far.
        if (back.Mode == GqlPathMode.Walk || back.Look != 1024 && spent < back.Look) { return true; }
        back.Look = Math.Max(back.Look, spent);
        bool some = PhysicalIdentities(back.Forward, back.Graph.Start, length, back.Mode, null, back.Look, operation, budget, token).Any();
        back.Look *= 2;
        return some;
    }

    // Whether the pattern and the mode allow a path beyond the last length that the engine follows. The next length alone
    // does not tell: in a cycle of two nodes, no walk between the same ends has it.
    private static async ValueTask<bool> GoesOnAsync(LocalPathBack back, int length, long spent, GraphOperation operation,
        ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        long before = budget.Consumed - spent;
        while (await ReadLengthAsync(back, ++length, budget.Consumed - before, operation, budget, parameters, token).ConfigureAwait(false))
        {
            if (PhysicalIdentities(back.Forward, back.Graph.Start, length, back.Mode, (hops, vertex) => back.Leads(length, hops, vertex),
                long.MaxValue, operation, budget, token).Any()) { return true; }
        }
        return false;
    }

    // What the matcher walks for one length. Where a sequence of hops has one sequence of states, the hops that lead
    // to the target are the pattern's own: the matcher walks them once for all paths. Elsewhere two decompositions
    // can hold the same relationships, so each sequence of relationships is listed once and then replayed.
    private static IEnumerable<PathSearch> LengthSearches(GraphPathPlan plan, LocalPathBack back, int length, GraphOperation operation,
        ExpansionBudget budget, CancellationToken token)
    {
        var states = back.Graph.Search.States;
        if (back.Graph.Search.OneState)
        {
            var positions = new int[length + 1];
            for (int i = 0; i < length; i++) { positions[i + 1] = states[positions[i]].Steps[0].Next; }
            yield return new PathSearch(plan)
            {
                Start = back.Graph.Start, End = back.Target, HopLimit = length, ExactLength = true,
                Hops = (hops, node) => Leading(back, length, hops, new LocalPathVertex(node, positions[hops]), budget),
            };
            yield break;
        }
        foreach (var identity in PhysicalIdentities(back.Forward, back.Graph.Start, length, plan.Mode,
            (hops, vertex) => back.Leads(length, hops, vertex), long.MaxValue, operation, budget, token))
        { yield return Replay(plan, back.Graph.Start, back.Target, identity!); }
    }

    private static IEnumerable<ulong> Leading(LocalPathBack back, int length, int hops, LocalPathVertex vertex, ExpansionBudget budget)
    {
        if (!back.Forward.TryGetValue(vertex, out var outgoing)) { yield break; }
        foreach (var hop in outgoing)
        {
            if (back.Leads(length, hops + 1, hop.Vertex)) { yield return hop.Edge; }
            else { budget.Consume(); }
        }
    }

    private static PathSearch Replay(GraphPathPlan plan, ulong start, ulong end, IReadOnlyList<ulong> identity)
        => new(plan) { Start = start, End = end, HopLimit = identity.Count, ExactLength = true, Hops = (hops, _) => [identity[hops]] };

    // Breadth-first from the start, over the hops that a state accepts. It retains vertices and accepted hops,
    // never path histories. It stops where the pattern ends, and with a target as soon as it knows the target's
    // smallest shortest path (one) or all of them; a later call goes on from there.
    private static async ValueTask ExploreAsync(LocalPathGraph graph, ulong? target, bool one, GraphOperation operation,
        ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        if (graph.Visits.Count == 0) { _ = Visit(new LocalPathVertex(graph.Start, 0), 0, default); }
        while (graph.Pending.TryPeek(out var current))
        {
            var visit = graph.Visits[current];
            if (graph.Search.Bounded && visit.Distance == graph.Search.Maximum || target is { } sought &&
                graph.Ends.TryGetValue(sought, out var ends) && (one || visit.Distance >= graph.Visits[ends[0]].Distance)) { return; }
            token.ThrowIfCancellationRequested(); operation.EnsureActive();
            graph.Pending.Dequeue();
            budget.Consume(); budget.SelectorStates++;
            if (visit.Steps.Count == 0) { continue; }
            await foreach (var edge in operation.Updates.StreamIncidentAsync(current.Node, graph.Direction, graph.Types, token, budget).ConfigureAwait(false))
            {
                ulong node = edge.SourceId == current.Node ? edge.TargetId : edge.SourceId;
                foreach (var step in visit.Steps)
                {
                    token.ThrowIfCancellationRequested(); operation.EnsureActive();
                    if (!LocalStepMatches(step, current.Node, node, edge, graph.Bindings, operation, budget, parameters, token)) { continue; }
                    budget.ConsumeViable();
                    var hop = new LocalPathHop(edge.Id, current);
                    var next = new LocalPathVertex(node, step.Next);
                    if (!graph.Visits.TryGetValue(next, out var reached)) { reached = Visit(next, visit.Distance + 1, hop); }
                    graph.Memory.Add(48); // Accepted hop and list growth.
                    reached.Incoming.Add(hop);
                }
            }
        }

        LocalPathVisit Visit(LocalPathVertex vertex, int distance, LocalPathHop hop)
        {
            token.ThrowIfCancellationRequested(); budget.Consume();
            graph.Memory.Add(320); // Visit, list header, dictionaries, queue and growth.
            var state = graph.Search.States[vertex.State];
            IReadOnlyList<LocalPathStep> steps = state.Steps;
            bool accepts = state.Accepts;
            if (state.Skips.Count != 0) { (steps, accepts) = Leave(graph, vertex, operation, budget, parameters, token); }
            var visit = new LocalPathVisit(distance, hop, steps);
            graph.Visits.Add(vertex, visit);
            graph.Pending.Enqueue(vertex);
            if (accepts)
            {
                if (!graph.Ends.TryGetValue(vertex.Node, out var ends)) { graph.Ends.Add(vertex.Node, ends = []); }
                ends.Add(vertex);
            }
            return visit;
        }
    }

    // The hops that a node may take once it also stands in every state that needs no hop.
    private static (IReadOnlyList<LocalPathStep> Steps, bool Accepts) Leave(LocalPathGraph graph, LocalPathVertex vertex, GraphOperation operation,
        ExpansionBudget budget, IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        var steps = new List<LocalPathStep>();
        bool accepts = false;
        GraphNode? known = null;
        var seen = new HashSet<int> { vertex.State };
        var pending = new Stack<int>([vertex.State]);
        while (pending.TryPop(out int current))
        {
            token.ThrowIfCancellationRequested(); budget.Consume();
            var state = graph.Search.States[current];
            steps.AddRange(state.Steps);
            accepts |= state.Accepts;
            foreach (var skip in state.Skips)
            {
                if (seen.Contains(skip.Next)) { continue; }
                if (skip.Nodes.Count != 0)
                {
                    if (known is null && operation.Updates.FindNode(vertex.Node) is { } stored) { known = GraphDatabase.Materialize(stored); }
                    if (known is not { } node) { continue; }
                    using var memory = budget.Memory.Reserve(GraphValueMemory.Node(node, token) + 80L * (graph.Bindings.Count + 1));
                    if (!MayMatch(skip.Nodes, node, new Dictionary<string, object?>(graph.Bindings, StringComparer.Ordinal), operation, parameters)) { continue; }
                }
                seen.Add(skip.Next); pending.Push(skip.Next);
            }
        }
        graph.Memory.Add(56 + 16L * steps.Count);
        return (steps, accepts);
    }

    // The hops that lead to the target, read back from it: those of its shortest paths, or all of them.
    private static Dictionary<LocalPathVertex, List<LocalPathHop>> ReachBack(LocalPathGraph graph, ulong target, int? shortest,
        GraphOperation operation, ExpansionBudget budget, GraphMemoryOwner memory, CancellationToken token)
    {
        memory.Add(512);
        var seen = new HashSet<LocalPathVertex>();
        var forward = new Dictionary<LocalPathVertex, List<LocalPathHop>>();
        var pending = new Queue<LocalPathVertex>();
        foreach (var end in graph.Ends[target])
        { if (shortest is null || graph.Visits[end].Distance == shortest) { memory.Add(96); seen.Add(end); pending.Enqueue(end); } }
        while (pending.TryDequeue(out var current))
        {
            var visit = graph.Visits[current];
            foreach (var hop in visit.Incoming)
            {
                token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                if (shortest is not null && graph.Visits[hop.Vertex].Distance != visit.Distance - 1) { continue; }
                if (!forward.TryGetValue(hop.Vertex, out var outgoing))
                { memory.Add(144); forward.Add(hop.Vertex, outgoing = []); }
                memory.Add(48); outgoing.Add(new LocalPathHop(hop.Edge, current));
                if (seen.Contains(hop.Vertex)) { continue; }
                memory.Add(96); seen.Add(hop.Vertex); pending.Enqueue(hop.Vertex);
            }
        }
        foreach (var hops in forward.Values) { SortHops(hops, operation, budget, token); }
        return forward;
    }

    // The hops of the longest path that the mode can admit: each node or each relationship once.
    private static long LongestPath(Dictionary<LocalPathVertex, List<LocalPathHop>> forward, GqlPathMode mode, ExpansionBudget budget,
        GraphMemoryOwner memory, CancellationToken token)
    {
        if (mode == GqlPathMode.Walk) { return long.MaxValue; }
        var seen = new HashSet<ulong>();
        foreach (var (vertex, hops) in forward)
        {
            if (mode != GqlPathMode.Trail) { Add(vertex.Node); }
            foreach (var hop in hops) { Add(mode == GqlPathMode.Trail ? hop.Edge : hop.Vertex.Node); }
        }
        return mode == GqlPathMode.Acyclic ? seen.Count - 1 : seen.Count;

        void Add(ulong identity)
        {
            token.ThrowIfCancellationRequested(); budget.Consume();
            if (seen.Contains(identity)) { return; }
            memory.Add(48); seen.Add(identity);
        }
    }

    private static void SortHops(List<LocalPathHop> hops, GraphOperation operation, ExpansionBudget budget, CancellationToken token)
    {
        try
        {
            hops.Sort((left, right) =>
            {
                token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume();
                int order = left.Edge.CompareTo(right.Edge);
                if (order == 0) { order = left.Vertex.Node.CompareTo(right.Vertex.Node); }
                return order != 0 ? order : left.Vertex.State.CompareTo(right.Vertex.State);
            });
        }
        catch (InvalidOperationException error) when (error.InnerException is { } cause)
        { ExceptionDispatchInfo.Capture(cause).Throw(); throw; }
    }

    // Every sequence of relationships of one length that the pattern and the mode allow, in identity order, each
    // once. A null says that the effort ended before the answer.
    private static IEnumerable<ulong[]?> PhysicalIdentities(Dictionary<LocalPathVertex, List<LocalPathHop>> forward,
        ulong start, int length, GqlPathMode mode, Func<int, LocalPathVertex, bool>? leads, long effort, GraphOperation operation,
        ExpansionBudget budget, CancellationToken token)
    {
        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(256 + 64L * (length + 1));
        var nodes = new ulong[length + 1];
        var edges = new ulong[length];
        var cursors = new int[length + 1];
        var merged = new long[length + 1];
        var hops = new List<LocalPathHop>?[length + 1];
        var vertices = new List<LocalPathVertex>();
        nodes[0] = start;
        hops[0] = forward.GetValueOrDefault(new LocalPathVertex(start, 0));
        int depth = 0;
        while (depth >= 0)
        {
            token.ThrowIfCancellationRequested(); operation.EnsureActive(); budget.Consume(); budget.SelectorStates++;
            if (effort-- == 0) { yield return null; yield break; }
            if (depth == length)
            {
                yield return edges.ToArray();
                depth--; continue;
            }
            if (mode == GqlPathMode.Simple && depth > 0 && nodes[depth] == start ||
                hops[depth] is not { } next || cursors[depth] == next.Count)
            {
                if (merged[depth] != 0) { memory.Release(merged[depth]); merged[depth] = 0; }
                depth--; continue;
            }
            // One relationship to one node, with every state that the hop leads to.
            var hop = next[cursors[depth]];
            vertices.Clear();
            for (; cursors[depth] < next.Count && next[cursors[depth]] is var same && same.Edge == hop.Edge && same.Vertex.Node == hop.Vertex.Node; cursors[depth]++)
            {
                if (leads is not null && !leads(depth + 1, same.Vertex) || vertices.Count != 0 && vertices[^1] == same.Vertex) { continue; }
                vertices.Add(same.Vertex);
            }
            bool accepted = vertices.Count != 0;
            for (int i = 0; accepted && i <= depth; i++)
            {
                accepted = !(mode == GqlPathMode.Trail && i < depth && edges[i] == hop.Edge ||
                    mode is GqlPathMode.Acyclic or GqlPathMode.Simple && nodes[i] == hop.Vertex.Node &&
                    (mode == GqlPathMode.Acyclic || hop.Vertex.Node != start));
            }
            if (!accepted) { continue; }
            edges[depth] = hop.Edge; nodes[depth + 1] = hop.Vertex.Node;
            depth++; cursors[depth] = 0;
            hops[depth] = forward.GetValueOrDefault(vertices[0]);
            if (vertices.Count == 1) { continue; }
            var all = new List<LocalPathHop>();
            foreach (var vertex in vertices)
            {
                if (!forward.TryGetValue(vertex, out var some)) { continue; }
                memory.Add(48L * some.Count); merged[depth] += 48L * some.Count;
                all.AddRange(some);
            }
            SortHops(all, operation, budget, token);
            hops[depth] = all;
        }
    }

    private static bool LocalStepMatches(LocalPathStep step, ulong from, ulong to, StoredGraphRelationship stored,
        Dictionary<string, object?> endpoints, GraphOperation operation, ExpansionBudget budget,
        IReadOnlyDictionary<string, object?>? parameters, CancellationToken token)
    {
        if (!GraphLabelEvaluator.Accepts(step.Edge, stored.Type) ||
            step.Edge.Direction == GqlPatternDirection.Outgoing && stored.SourceId != from ||
            step.Edge.Direction == GqlPatternDirection.Incoming && stored.TargetId != from) { return false; }
        if (step.From.Count == 0 && step.To.Count == 0 && step.Edge.Properties.Count == 0 && step.Edge.Predicate is null &&
            (step.Edge.Variable is null || !endpoints.ContainsKey(step.Edge.Variable))) { return true; }
        using var memory = new GraphMemoryOwner(budget.Memory);
        memory.Add(512 + 80L * (endpoints.Count + step.From.Count + step.To.Count + 1));
        budget.Consume(); budget.Consume();
        operation.EnsureActive();
        if (operation.Updates.FindNode(from) is not { } source || operation.Updates.FindNode(to) is not { } target) { return false; }
        operation.EnsureActive();
        var left = GraphDatabase.Materialize(source);
        var right = GraphDatabase.Materialize(target);
        var edge = GraphDatabase.Materialize(stored);
        memory.RetainValue(left, token); memory.RetainValue(right, token); memory.RetainValue(edge, token);
        var bindings = new Dictionary<string, object?>(endpoints, StringComparer.Ordinal);
        if (!Accept(step.Edge.Variable, edge, bindings) || !Bind(step.From, left) || !Bind(step.To, right)) { return false; }
        try
        {
            // In the order of the matcher, so that a condition that is false hides the failure of a later one.
            return Check(step.From, left) &&
                PropertiesMatch(step.Edge.Properties, edge.Properties, bindings, operation.EvaluationContext, parameters) &&
                (step.Edge.Predicate is null || PredicateMatches(step.Edge.Predicate, bindings, operation, parameters)) &&
                Check(step.To, right);
        }
        // The hop may lead to no target. The matcher meets the error when it walks a path over this hop.
        catch (GraphPlanningException error) when (IsExpressionFailure(error)) { return true; }

        bool Bind(IReadOnlyList<GqlNodePattern> patterns, GraphNode node)
            => patterns.All(pattern => GraphLabelEvaluator.Accepts(pattern, node.Labels) && Accept(pattern.Variable, node, bindings));
        bool Check(IReadOnlyList<GqlNodePattern> patterns, GraphNode node)
            => patterns.All(pattern => PropertiesMatch(pattern.Properties, node.Properties, bindings, operation.EvaluationContext, parameters) &&
                (pattern.Predicate is null || PredicateMatches(pattern.Predicate, bindings, operation, parameters)));
    }
}
