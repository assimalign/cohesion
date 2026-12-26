using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

// A kept plan holds what follows from the text, the catalog and the kinds of the parameters. An execution
// binds it: it supplies the parameters and the page, and it chooses every anchor for its own values and the
// current estimates. What the copy does not expect ends it, and the statement is planned in full.
internal sealed partial class GraphPlanner
{
    private const int maxVectorLimit = 4096;
    private static readonly GraphAnchor _openAnchor = new(0, null, null, null);

    internal (GraphPlan? Plan, GraphCompositePlan? Composite) PlanShared(GqlQueryExpression query, GraphParameters? parameters,
        bool paths, CancellationToken token, GraphStatement shared)
    {
        // The catalog may change while the planner reads it. The plan then belongs to the older state.
        long? state = shared.Text.Length <= DatabaseStatementCache<GraphStatement>.TextLimit ? _database.Catalog.FindVersion(_snapshot) : null;
        if (state is not { } version) { return PlanWhole(query, parameters, paths, token, null); }
        if (FindPlan(shared, version, parameters, paths) is { Plan: { } known } entry)
        {
            _parameters = parameters;
            var bound = (known.Plan is null ? null : Copy(known.Plan, keep: false, token),
                known.Composite is null ? null : Copy(known.Composite, keep: false, token));
            if (!_refused)
            {
                _database.Statements.Use(entry);
                return bound;
            }
            _refused = false;
        }
        long start = GC.GetAllocatedBytesForCurrentThread();
        var work = new GraphReductionWork(token);
        ReductionState.SharedWork = work;
        _keeps = true;
        var planned = PlanWhole(query, parameters, paths, token, work);
        // The analysis of REDUCE reads the items of a supplied list, and their number counts against its limit.
        if (work.IsUsed && parameters?.Values.Any(GraphCompositeValues.IsComposite) == true) { return planned; }
        var plan = planned.Plan is null ? null : Copy(planned.Plan, keep: true, token);
        var composite = planned.Composite is null ? null : Copy(planned.Composite, keep: true, token);
        if (!_refused)
        {
            var kept = new GraphPlannedStatement(plan, composite, paths, version, GraphPlannedStatement.Describe(parameters));
            _database.Statements.Add(shared.With(kept, GC.GetAllocatedBytesForCurrentThread() - start));
        }
        return planned;
    }

    private (GraphPlan? Plan, GraphCompositePlan? Composite) PlanWhole(GqlQueryExpression query, GraphParameters? parameters,
        bool paths, CancellationToken token, GraphReductionWork? work)
        => query.Composite is null ? (PlanBody(query, parameters, paths, token), null)
            : (null, PlanCompositeBody(query, parameters, paths, token, sharedWork: work));

    // A plan refers to the nodes of its own tree, so the plan of another tree of the same text is no match.
    private GraphStatement? FindPlan(GraphStatement shared, long version, GraphParameters? parameters, bool paths)
    {
        foreach (var entry in _database.Statements.Read(shared.Text))
        {
            if (ReferenceEquals(entry.Syntax, shared.Syntax) && entry.Plan is { } plan &&
                plan.Version == version && plan.Paths == paths && plan.Accepts(parameters)) { return entry; }
        }
        return null;
    }

    private GraphAnchor Anchor(GraphPathShape shape, AnchorSources sources, GqlExpression? predicate, IReadOnlySet<string> bound,
        IReadOnlySet<string>? inputs, CancellationToken token, bool sourceOnly, bool merging)
    {
        var scans = predicate is not null && inputs is not null && _database.Store.HasPointIndexes ? new List<GraphAnchor>() : null;
        var anchor = ChooseAnchor(shape, sources, bound, token, sourceOnly, merging, scans, inputs);
        return scans is not null && anchor.Property is null && anchor.UnionLabels is null
            ? PointAnchor(anchor, scans, shape, predicate!, inputs!, bound, token) : anchor;
    }

    private static IReadOnlySet<string> Names(HashSet<string> variables)
        => variables.Count == 0 ? FrozenSet<string>.Empty : new HashSet<string>(variables, StringComparer.Ordinal);

    // Reads OFFSET, LIMIT and the LIMIT of SEARCH. Null when the value is none.
    private long? PageNumber(GqlExpression expression) => GraphExpressionEvaluator.ParameterOrLiteral(expression, _parameters) switch
    {
        byte number => number,
        sbyte number when number >= 0 => number,
        short number when number >= 0 => number,
        ushort number => number,
        int number when number >= 0 => number,
        uint number => number,
        long number when number >= 0 => number,
        ulong number when number <= long.MaxValue => (long)number,
        _ => null,
    };

    private long? BindPage(GqlExpression? expression)
    {
        if (expression is null) { return null; }
        long? number = PageNumber(expression);
        _refused |= number is null;
        return number;
    }

    // Copies a plan without what one execution supplies (keep), or a kept plan with it. The subplans of
    // EXISTS and of pattern comprehensions refer to each other through one registry, which is copied once.
    private GraphPlan Copy(GraphPlan plan, bool keep, CancellationToken token,
        IReadOnlyDictionary<GqlExpression, GraphCorrelatedSubplan>? from = null, IReadOnlyDictionary<GqlExpression, GraphCorrelatedSubplan>? to = null)
    {
        _refused |= !RuntimeHelpers.TryEnsureSufficientExecutionStack();
        if (_refused) { return plan; }
        var functions = plan.FunctionBindings;
        if (functions is GraphCorrelatedBindings correlated)
        {
            if (!ReferenceEquals(correlated.Subplans, from))
            {
                var subplans = new Dictionary<GqlExpression, GraphCorrelatedSubplan>(correlated.Subplans.Count, ReferenceEqualityComparer.Instance);
                (from, to) = (correlated.Subplans, subplans);
                foreach (var pair in from) { subplans.Add(pair.Key, pair.Value with { Plan = Copy(pair.Value.Plan, keep, token, from, to) }); }
            }
            functions = correlated.With(to!);
        }
        var stages = plan.Stages;
        IReadOnlyList<GraphMatchClausePlan> clauses;
        GraphSortPagePlan? page;
        if (stages.Count == 0)
        {
            clauses = plan.MatchClauses.Count == 0 ? plan.MatchClauses : plan.MatchClauses.Select(clause => Copy(clause, keep, token)).ToArray();
            page = Copy(plan.SortPage, plan, keep, token);
        }
        else
        {
            var copies = new GraphStagePlan[stages.Count];
            for (int i = 0; i < copies.Length; i++) { copies[i] = Copy(stages[i], keep, token, from, to); }
            stages = copies;
            clauses = copies.SelectMany(stage => stage.Plan.MatchClauses).ToArray();
            page = copies[^1].Plan.SortPage;
        }
        return plan with
        {
            MatchClauses = clauses,
            Stages = stages,
            Grouping = keep && plan.Grouping is { } grouping ? grouping with { Scope = null } : plan.Grouping,
            SortPage = page,
            Parameters = keep ? null : _parameters,
            FunctionBindings = functions,
        };
    }

    private GraphStagePlan Copy(GraphStagePlan stage, bool keep, CancellationToken token,
        IReadOnlyDictionary<GqlExpression, GraphCorrelatedSubplan>? from, IReadOnlyDictionary<GqlExpression, GraphCorrelatedSubplan>? to)
    {
        var plan = Copy(stage.Plan, keep, token, from, to);
        return stage switch
        {
            GraphCallStagePlan call => call with { Plan = plan, Inner = plan, Composite = call.Composite is null ? null : Copy(call.Composite, keep, token) },
            GraphCompositeStagePlan composite => new GraphCompositeStagePlan((GqlCompositeStage)composite.Stage, plan, Copy(composite.Composite, keep, token)),
            _ => stage with { Plan = plan },
        };
    }

    private GraphCompositePlan Copy(GraphCompositePlan plan, bool keep, CancellationToken token)
        => plan with { Operands = plan.Operands.Select(operand => Copy(operand, keep, token)).ToArray() };

    private GraphMatchClausePlan Copy(GraphMatchClausePlan clause, bool keep, CancellationToken token)
    {
        if (clause is GraphSearchPlan search)
        {
            if (keep) { return search with { Limit = null }; }
            bool vector = search.Search.Kind == GqlSearchIndexKind.Vector;
            long? limit = BindPage(search.Search.Limit);
            _refused |= limit > (vector ? maxVectorLimit : int.MaxValue) ||
                (vector ? _database.Store.FindVectorIndex(search.Index.Name, _snapshot) is null : _database.Store.FindPostings(search.Index.Name, _snapshot) is null);
            return search with { Limit = (int?)limit };
        }
        var predicate = clause.Paths.Any(path => path.Selection is not null) ? null : clause.Predicate;
        var sources = keep ? null : new AnchorSources(this, predicate, _parameters);
        var paths = new GraphPathPlan[clause.Paths.Count];
        for (int i = 0; i < paths.Length; i++)
        {
            if (clause.Paths[i] is not GraphSharedPathPlan { Shape: { } shape } path)
            {
                _refused = true;
                return clause;
            }
            paths[i] = sources is null ? path with { Anchor = _openAnchor }
                : new GraphPathPlan(path.Pattern, Anchor(shape, sources, predicate, path.Bound, path.Inputs, token,
                    sourceOnly: path.Selection is not null, merging: clause.Stage is GqlMergeStage)) { Shape = shape, Selection = path.Selection };
        }
        return clause with { Paths = paths };
    }

    // The set of the grouped expressions compares them by structure. Its comparer remembers hashes, so each
    // execution has its own.
    private GraphSortPagePlan? Copy(GraphSortPagePlan? page, GraphPlan plan, bool keep, CancellationToken token)
    {
        if (page is null) { return null; }
        var grouped = page.Keys.Count == 0 || plan.Grouping is null ? null : page.GroupedExpressions;
        return page with
        {
            Offset = keep ? 0 : BindPage(plan.Query.Offset) ?? 0,
            Limit = keep ? null : BindPage(plan.Query.Limit),
            GroupedExpressions = grouped is null ? null
                : new HashSet<GqlExpression>(grouped, keep ? ReferenceEqualityComparer.Instance : new GraphExpressionShape(token)),
        };
    }
}
