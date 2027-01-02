using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // A join that runs for each enclosing row keeps the hash of a whole table from run to run, and it builds none while no row
    // reaches the step. So one run pays this part of the build.
    private const double repeatedBuild = 0.1;
    // Without a sort to save, a walk needs more probes to pay for a search.
    private const int walkSearchRows = 64;

    // The group may change order. The other steps keep their complete conditions and
    // follow the group in written order. All masks use the original binding ordinals.
    private SqlJoinPlan? SearchFlatJoin(SqlJoinPlan plan,
        Func<SqlRelationSource, SqlAccessPath, double, SqlAccessPath> choose,
        Func<SqlCatalogTable, SqlIndexSeekPath?, BTreeRangeCount?> probe,
        Func<SqlJoinInput[], BTreeRangeCount?[], SqlJoinPlan> costBound, bool canSpill, CancellationToken cancellationToken,
        SqlGroupPlan? grouping, bool allowOrder, SqlStatementContext statement)
    {
        int count = plan.Bindings.Count;
        var terms = new List<(SqlBoundExpression Expression, ulong Inputs)>();
        HashSet<SqlBoundExpression>? fallible = null, joining = null;
        List<SqlBoundExpression>? remaining = null;
        List<(SqlBoundExpression Expression, ulong Inputs)>? outer = null;
        var read = new HashSet<int>();
        ulong group = 1, optional = 0;
        bool stored = plan.Bindings[0].Source.Table is not null, earlierInner = false;
        foreach (var step in plan.Steps)
        {
            ulong bit = 1ul << step.Binding;
            if (step.Kind == SqlJoinType.LeftOuter) { optional |= bit; }
            bool joins = stored && step.Kind is SqlJoinType.Inner or SqlJoinType.Cross &&
                plan.Bindings[step.Binding].Source.Table is not null;
            int start = terms.Count;
            // A guard keeps a term that can fail behind the terms before it. Each step that is built below sets its own.
            foreach (var term in SqlPredicateImplication.Conjuncts(step is SqlWhereJoinStep added ? added.Written.Condition : step.Condition,
                throughTrue: true))
            {
                if (term is SqlBoundConstant { Value: true }) { continue; }
                if (InputsOf(term) is { } needed)
                {
                    joins &= (needed & ~(group | bit)) == 0;
                    terms.Add((term, needed));
                    continue;
                }
                if (RequiresWrittenJoin(term)) { return null; }
                if (step.Kind == SqlJoinType.LeftOuter) { continue; }
                ulong referenced = References(term);
                if (term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } && !IsLocal(referenced)) { return null; }
                // A failing conjunct may see only rows of its entire written prefix.
                // A LEFT that it does not read preserves every such row.
                joins &= !earlierInner && (referenced & ~(group | bit)) == 0;
                if (joins) { (fallible ??= new(ReferenceEqualityComparer.Instance)).Add(term); }
                terms.Add((term, group | bit));
            }
            if (joins && step is SqlWhereJoinStep && KeyIsOutside(step.Condition, bit)) { joins = false; }
            if (joins) { group |= bit; }
            else
            {
                terms.RemoveRange(start, terms.Count - start);
                // An ON at the end of a block can reject even the extension.
                // Keep subsequent fallible tests behind it.
                earlierInner |= step.Kind != SqlJoinType.LeftOuter || step is SqlBlockStep;
                if (step is SqlWhereJoinStep)
                { (joining ??= new(ReferenceEqualityComparer.Instance)).UnionWith(SqlPredicateImplication.Conjuncts(step.Condition)); }
            }
        }
        int moved = terms.Count;
        // The part of the joined rows that the rest of the WHERE keeps. Each input checks its own conditions before the join.
        double passed = 1;
        foreach (var term in SqlPredicateImplication.Conjuncts(plan.Where))
        {
            var needed = InputsOf(term);
            if (stored && needed is { } moving && (moving & ~group) == 0) { terms.Add((term, moving)); continue; }
            (remaining ??= []).Add(term);
            if (stored && OuterInputsOf(term) is { } compared && (compared & ~group) == 0) { (outer ??= []).Add((term, compared)); }
            bool isChecked = needed is { } own && own != 0 && IsLocal(own) && (own & optional) == 0 || joining?.Contains(term) == true;
            if (!isChecked) { passed *= Share(term, _unmeasured); }
        }
        var crossing = terms.FindAll(term => !IsLocal(term.Inputs));
        var equalities = new List<SqlBoundBinary>();
        foreach (var (expression, _) in crossing) { if (ColumnEquality(expression) is { } equality) { equalities.Add(equality); } }

        var inputs = plan.Inputs.CopyToArray();
        var estimates = new BTreeRangeCount?[count];
        double cache = CachePages;
        var sizes = new double[count];
        Span<double> pages = stackalloc double[count];
        bool trackPages = false;
        for (int i = 0; i < count; i++)
        {
            var table = plan.Bindings[i].Source.Table;
            pages[i] = table is null ? 0 : OwnerPages(table);
            trackPages |= pages[i] > 1;
        }
        cache = CacheShare(cache, pages);
        var indexes = new SqlCatalogIndex[count][];
        var known = new Cardinalities();
        ulong few = 0;
        SqlReadOrder? shortOrder = null;
        // The rows that reach a step in the written order, while a key or a count limits every step before it.
        // Only the search puts a condition on the enclosing row at the step of its table.
        double reached = plan.FirstBinding == 0 && outer is null && Unique(inputs[0].Access) ? 1 : double.PositiveInfinity;
        for (int position = 0; position < count; position++)
        {
            int input = position < 2 && plan.FirstBinding == 1 ? 1 - position : position;
            var probed = position > 0 ? plan.Steps[position - 1].Access : null;
            bool isUnique = UniqueProbe(probed);
            if (position > 0 && !isUnique && !UnrestrictedProbe(plan, plan.Steps[position - 1])) { reached = double.PositiveInfinity; }
            // What the last step finds is the result, and no order finds it with less than these few probes. Only a choice
            // between several indexes needs their measures.
            if (position == count - 1 && reached <= SqlOuterSeekPath.AssumedRows && (isUnique || probed!.Alternatives is null))
            { return plan with { Inputs = inputs, InputEstimates = estimates }; }
            var source = plan.Bindings[input].Source;
            if (source.Table is not { } table)
            {
                var (expected, most) = DerivedRows(source, known, cancellationToken);
                sizes[input] = expected;
                indexes[input] = [];
                if (most <= 4) { few |= 1ul << input; }
                if (position == 0 && most <= SqlOuterSeekPath.AssumedRows && ShortPair(plan) && (most <= 4 || IsLong(1 - input)))
                { return plan with { Inputs = inputs, InputEstimates = estimates }; }
                continue;
            }
            var access = choose(source, inputs[input].Access, cache);
            if (!ReferenceEquals(access, inputs[input].Access)) { inputs[input] = inputs[input] with { Access = access }; }
            estimates[input] = access switch
            {
                SqlIndexSeekPath { Cost.Estimate: { } observed } => observed,
                SqlScanPath { Cost.Estimate: { } observed } => observed,
                SqlEmptyPath => new(0, true, 0, 0),
                SqlIndexSeekPath seek when Unique(seek) => null,
                _ => probe(table, access as SqlIndexSeekPath),
            };
            if (position == 0 && estimates[input] is { IsComplete: true, Count: <= SqlOuterSeekPath.AssumedRows } small &&
                !IsOuterKey(access) && ShortPair(plan))
            {
                // With two tiny scans even the hash build can cost less than
                // the probes. Compare the methods when both inputs are that small.
                if (access is SqlIndexSeekPath || small.Count <= 4 || IsLong(1 - input))
                {
                    if (allowOrder && access is not SqlIndexSeekPath { Keys.IsAll: false, Index.IsClustered: false })
                    { shortOrder = JoinOrder(plan, grouping, false); }
                    if (shortOrder is null) { return plan with { Inputs = inputs, InputEstimates = estimates }; }
                }
            }
            if (position > 0 && !isUnique)
            { reached *= access is SqlIndexSeekPath && estimates[input] is { IsComplete: true } counted ? Math.Max(1, counted.Count) : double.PositiveInfinity; }
            // An outer access estimates one invocation, not the size of the table.
            sizes[input] = TableSize(table, IsWholeScan(access) ? estimates[input] : null);
            indexes[input] = IndexesByName(plan.Bindings[input]);
        }

        if (trackPages)
        {
            Array.Resize(ref sizes, count * 2);
            pages.CopyTo(sizes.AsSpan(count));
        }
        var boundInputs = inputs.CopyToArray();
        var filters = new List<SqlBoundExpression>[count];
        for (int input = 0; input < count; input++)
        {
            HashSet<SqlBoundExpression>? distinct = null;
            filters[input] = DistinctConjuncts(inputs[input].Filter, ref distinct);
            int original = filters[input].Count;
            foreach (var term in terms)
            {
                if (term.Inputs == 1ul << input || input == 0 && term.Inputs == 0) { AddDistinct(filters[input], ref distinct, term.Expression); }
            }
            if (filters[input].Count != original) { inputs[input] = inputs[input] with { Filter = Combine(filters[input]) }; }
        }

        // The number of values in each column that a condition compares, zero while nobody asked.
        var values = new double[plan.Columns.Count];
        Func<int, double> measured = Values;
        var classes = new List<SqlLinearJoinClass>();
        foreach (var members in ConnectedColumns(equalities))
        {
            if (members.Count > 64) { return null; }
            classes.Add(DescribeClass(members));
        }
        var givers = new ulong[plan.Columns.Count];
        var partners = new ulong[count];
        foreach (var equality in equalities)
        {
            int left = ((SqlBoundColumn)equality.Left).Ordinal, right = ((SqlBoundColumn)equality.Right).Ordinal;
            Give(left, right, equality);
            Give(right, left, equality);
        }
        var conditions = new List<SqlLinearJoinCondition>();
        foreach (var (expression, needed) in crossing)
        {
            if (ColumnEquality(expression) is not null) { continue; }
            if (ComputedClass(expression) is { } computed) { classes.Add(computed); }
            else
            {
                ulong build = 0;
                if (expression is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } comparison &&
                    InputsOf(comparison.Left) is { } left && InputsOf(comparison.Right) is { } right && (left & right) == 0)
                { build = BitOperations.IsPow2(left) ? left : BitOperations.IsPow2(right) ? right : 0; }
                conditions.Add(new(needed, Math.Log(Math.Max(1e-9, Share(expression, measured)))) { HashInput = build });
            }
        }
        var hashes = new SqlHashJoinPath?[count];
        var ownKeys = new List<SqlBoundBinary>?[count];
        for (int i = 1; i < count; i++)
        {
            if ((group >> i & 1) == 0 && inputs[i].Access is not SqlEmptyPath) { DescribeStep(i, plan.Steps[i - 1]); }
        }
        bool reverseRest = (group & 2) == 0 && plan.Steps[0].Kind is SqlJoinType.Inner or SqlJoinType.Cross;
        if (reverseRest) { DescribeStep(0, plan.Steps[0]); }
        var provenPaths = PartialPaths(plan.Steps);
        var candidates = new List<(SqlCatalogIndex Index, int[] Ordinals, string? Proof)>[count];
        var described = new SqlLinearJoinInput[count];
        bool isRepeated = Array.Exists(inputs, static input => IsOuterKey(input.Access));
        for (int input = 0; input < count; input++) { described[input] = Describe(input, cache, statement, pages[input]); }

        bool exists = ReferenceEquals(plan.Limit, SqlRowCount.FirstRow);
        double limit = plan.OrderBy.Count == 0 && !plan.IsDistinct
            ? CostCount(plan.Limit, double.PositiveInfinity) + CostCount(plan.Offset, 0) : double.PositiveInfinity;
        // DISTINCT writes nothing to temporary files. Without them the rows of the result have to fit beside the rows that the
        // join keeps, so those get half of the memory. When no order fits in that half, the best one for the whole memory may
        // still run.
        double memory = _definitions.StatementMemoryBudget;
        canSpill &= !plan.IsDistinct;
        var graph = new SqlLinearJoinGraph(described, [.. classes], [.. conditions], limit)
        {
            Group = group, Optional = optional, Memory = canSpill ? memory : memory / 2,
            Overflow = canSpill ? SqlLinearJoinSearch.Spills : SqlLinearJoinSearch.Fails,
        };
        if (optional != 0 && plan.Steps.Exists(static step => step is SqlBlockStep))
        { graph = new SqlBlockJoinGraph(graph, plan.Steps); }
        int length = BitOperations.PopCount(group);
        bool isGreedy = length > SqlLinearJoinSearch.ExactRelationLimit || PreferGreedyJoinSearchForTest?.Invoke() == true;
        var found = Search(graph);
        if (!canSpill && KeptBytes(found.Steps) > memory / 2)
        {
            graph = graph with { Memory = memory };
            found = Search(graph);
        }

        var written = new SqlLinearJoinStep[count];
        for (int i = 0; i < count; i++) { written[i] = new(i, SqlLinearJoinSearch.Loop); }
        double boundCost = SqlLinearJoinSearch.Price(graph, [], written, exists);
        if ((group & 2) != 0 || reverseRest)
        {
            var reversed = written.AsSpan().ToArray();
            reversed[0] = new(1, SqlLinearJoinSearch.Loop);
            reversed[1] = new(0, SqlLinearJoinSearch.Loop);
            double reverseCost = SqlLinearJoinSearch.Price(graph, [], reversed, exists);
            if (reverseCost < boundCost) { written = reversed; boundCost = reverseCost; }
        }
        bool accepted = found.Cost < boundCost * (1 - 1e-9) &&
            (canSpill || KeptBytes(found.Steps) <= Math.Max(memory / 2, KeptBytes(written)));
        bool considerLoops = allowOrder && !isRepeated &&
            described[(accepted ? found.Steps : written)[0].Input].Kept >= walkSearchRows &&
            Array.Exists(described, static input => input.Indexes.Length != 0 && input.Kept >= walkSearchRows);
        var facts = shortOrder ?? (allowOrder ? JoinOrder(plan, grouping, considerLoops) : null);
        if (facts is not null)
        {
            var ordering = grouping?.OrderBy ?? plan.OrderBy;
            double joined = SqlLinearJoinSearch.JoinedRows(graph);
            double bound = CostCount(grouping?.Limit ?? plan.Limit, double.PositiveInfinity) +
                CostCount(grouping?.Offset ?? plan.Offset, 0);
            int keys = grouping?.Keys.Count ?? (plan.IsDistinct ? plan.Projections.Count : 0);
            double best = (accepted ? found.Cost : boundCost) +
                (keys > 0 || grouping is not null ? HashWork(joined, keys) : 0);
            var normalSteps = accepted ? found.Steps : written;
            double normalCost = best, fullPrice = best;
            var fullSteps = normalSteps;
            SqlAccessPath? driverPath = null, fullPath = null;
            double perRow = 0;
            bool uncertain = double.IsFinite(bound) && bound > 0 && (grouping?.Having is not null ||
                plan.Where is not null || Array.Exists(inputs, static i => i.Filter is not null) ||
                plan.Steps.Exists(step => step.Kind == SqlJoinType.Inner));
            bool safe = !uncertain && !plan.IsDistinct || Repeatable(plan, grouping);
            if (!safe) { bound = double.PositiveInfinity; }
            // Cap extra searches for a walk, independent of the number of
            // equalities. Prefer the largest eligible drivers.
            ulong drivers = 0;
            // Build the equality-to-inner-input map once. A star can have
            // many indexes with the same leading column on every arm.
            var leading = considerLoops ? new HashSet<int>() : null;
            var partnersByKey = considerLoops ? new Dictionary<int, ulong>() : null;
            if (partnersByKey is not null)
            {
                for (int i = 0; i < count; i++)
                {
                    var binding = plan.Bindings[i];
                    foreach (var inner in candidates[i])
                    {
                        int column = facts.Leading(binding.Source.Table!, binding.Offset, inner.Index);
                        partnersByKey[column] = partnersByKey.GetValueOrDefault(column) | (1ul << i);
                    }
                }
                ulong eligible = 0;
                for (int i = 0; i < count; i++)
                {
                    if ((group >> i & 1) == 0 || described[i].Kept < walkSearchRows) { continue; }
                    FindWalks(i, leading!, partnersByKey, facts);
                    if (leading!.Count != 0) { eligible |= 1ul << i; }
                }
                for (int next = 0; next < 4 && eligible != 0; next++)
                {
                    int largest = BitOperations.TrailingZeroCount(eligible);
                    for (ulong bits = eligible & (eligible - 1); bits != 0; bits &= bits - 1)
                    {
                        int i = BitOperations.TrailingZeroCount(bits);
                        if (sizes[i] > sizes[largest]) { largest = i; }
                    }
                    drivers |= 1ul << largest;
                    eligible &= ~(1ul << largest);
                }
            }

            void FindWalks(int first, HashSet<int> keys, Dictionary<int, ulong> byKey, SqlReadOrder facts)
            {
                keys.Clear();
                var binding = plan.Bindings[first];
                ulong others = ~(1ul << first);
                foreach (var index in indexes[first])
                {
                    if (index.Posting is not null) { continue; }
                    int column = facts.Leading(binding.Source.Table!, binding.Offset, index);
                    if ((byKey.GetValueOrDefault(column) & others) != 0) { keys.Add(column); }
                    if ((byKey.GetValueOrDefault(-column) & others) != 0) { keys.Add(-column); }
                }
            }

            for (int driver = 0; driver < count; driver++)
            {
                if ((group & 1ul << driver) == 0 || inputs[driver].Access is SqlEmptyPath) { continue; }
                var binding = plan.Bindings[driver];
                bool walks = (drivers >> driver & 1) != 0;
                if (walks) { FindWalks(driver, leading!, partnersByKey!, facts); }
                if (!walks && grouping is null && plan.OrderBy.Count == 0 && !plan.IsDistinct) { continue; }
                foreach (var candidate in ReadChoices(facts, driver, binding.Source, binding.Offset,
                    plan.Inputs[driver].Access, inputs[driver].Access, sizes[driver], described[driver].Kept,
                    described[driver].ReadCost, known, statement, cache, cancellationToken, walks ? leading : null))
                {
                    var strategy = candidate.Strategy;
                    bool sort = ordering.Count != 0 && !strategy.SortRemoved;
                    if (sort && grouping is not null && grouping.Projections.Exists(p => RetentionHasVolatileCall(p.Value)))
                    { continue; }
                    double outputs = strategy.Slots is null ? joined : Math.Min(joined, Math.Max(1, candidate.Groups));
                    // Give Fraction a row bound equivalent to the requested number of groups.
                    double target = sort || grouping is { IsDistinct: true } || grouping is { Keys.Count: 0 } ||
                        grouping is not null && strategy.Slots is null || uncertain && Strategy(candidate.Path) is null
                        ? double.PositiveInfinity : bound * (joined / outputs);
                    var adjusted = described.AsSpan().ToArray();
                    adjusted[driver] = adjusted[driver] with { ReadCost = candidate.Work };
                    if (walks && candidate.Path is SqlOrderedIndexPath walkPath)
                    {
                        int column = facts.Leading(binding.Source.Table!, binding.Offset, walkPath.Index);
                        if (walkPath.Reverse) { column = -column; }
                        for (int i = 0; i < count; i++)
                        {
                            if (i == driver) { continue; }
                            var other = plan.Bindings[i];
                            for (int j = 0; j < candidates[i].Count; j++)
                            {
                                var index = candidates[i][j].Index;
                                if (facts.Leading(other.Source.Table!, other.Offset, index) != column) { continue; }
                                if (ReferenceEquals(adjusted[i].Indexes, described[i].Indexes))
                                { adjusted[i] = adjusted[i] with { Indexes = described[i].Indexes.AsSpan().ToArray() }; }
                                adjusted[i].Indexes[j] = adjusted[i].Indexes[j] with { InStep = true };
                            }
                        }
                    }
                    var compared = graph with { Inputs = adjusted, Limit = target };
                    // Equal columns in a star can put every tree of every arm first.
                    // Price a move in the winning order instead of enumerating all
                    // subsets or running the greedy search again for every such tree.
                    SqlLinearJoinResult attempt;
                    if (length > 4)
                    {
                        var movedSteps = new SqlLinearJoinStep[count];
                        movedSteps[0] = new(driver, SqlLinearJoinSearch.Loop);
                        int at = 1;
                        foreach (var step in normalSteps) { if (step.Input != driver) { movedSteps[at++] = step; } }
                        double movedCost = SqlLinearJoinSearch.Price(compared, movedSteps.AsSpan(0, 1), movedSteps.AsSpan(1), exists);
                        attempt = found with { Steps = movedSteps, Cost = movedCost };
                    }
                    else { attempt = Search(compared, driver); }
                    // An order that saves a sort may keep no more rows in memory than the join needs without it.
                    if (!canSpill && KeptBytes(attempt.Steps) > Math.Max(memory / 2, KeptBytes(normalSteps))) { continue; }
                    double price = attempt.Cost;
                    if (strategy.Adjacent is { } adjacent)
                    { foreach (bool matches in adjacent) { if (matches) { price -= HashWork(joined, 1); } } }
                    if (strategy.SortRemoved)
                    { price -= SqlLinearJoinSearch.ScanCost * SortWork(outputs, bound, outputs <= 512); }
                    if ((grouping is not null || plan.IsDistinct) && strategy.Slots is null) { price += HashWork(joined, keys); }
                    double total = !double.IsFinite(target) || target >= joined ? attempt.Cost :
                        SqlLinearJoinSearch.Price(compared with { Limit = double.PositiveInfinity }, attempt.Steps, [], exists);
                    double full = total + (price - attempt.Cost);
                    if (full <= fullPrice)
                    { fullPrice = full; fullPath = candidate.Path; fullSteps = attempt.Steps; }
                    if (price > best || price == best && Strategy(candidate.Path) is null) { continue; }
                    best = price;
                    perRow = total / Math.Max(1, candidate.Visits);
                    found = attempt;
                    driverPath = candidate.Path;
                    accepted = true;
                }
            }
            if (driverPath is not null)
            {
                int first = found.Steps[0].Input;
                var active = Strategy(driverPath);
                bool needsSet = plan.IsDistinct && active?.Slots is null;
                bool trial = uncertain && !ReferenceEquals(driverPath, fullPath) && perRow > 0;
                if (active is not null && safe && (trial || needsSet))
                {
                    // Build the alternative before replacing the first path. Its inputs
                    // own a separate vector, with the same pushed restrictions.
                    var steps = needsSet ? normalSteps : fullSteps;
                    var alternative = Build(steps) with { Inputs = inputs.CopyToArray() };
                    if (outer is not null) { alternative = alternative with { Steps = CheckOuterRow(alternative, outer) }; }
                    if (!needsSet && fullPath is not null)
                    {
                        int start = steps[0].Input;
                        ((SqlJoinInput[])alternative.Inputs)[start] = inputs[start] with { Access = fullPath };
                    }
                    var other = new SqlSearchedJoinPlan(alternative, 0, 0, normalCost, "", false);
                    var progress = new ReadTrial(active, other, trial ? Math.Max(1, fullPrice) / perRow : double.PositiveInfinity,
                        trial ? bound : 0);
                    driverPath = WithStrategy(driverPath, progress);
                }
                inputs[first] = inputs[first] with { Access = driverPath };
            }
        }
        var taken = accepted ? found.Steps : written;
        double takenCost = accepted ? found.Cost : boundCost;
        var selected = Build(taken);
        if (outer is not null) { selected = selected with { Steps = CheckOuterRow(selected, outer) }; }
        var order = new StringBuilder().Append('(', count - 1).Append(Name(selected.FirstBinding));
        bool isReordered = selected.FirstBinding != 0;
        for (int i = 0; i < selected.Steps.Count; i++)
        {
            order.Append(',').Append(Name(selected.Steps[i].Binding)).Append(')');
            isReordered |= selected.Steps[i].Binding != i + 1;
        }
        var searched = isGreedy
            ? new SqlHeuristicJoinPlan(selected, found.States, found.Evaluations, found.Evaluations, boundCost, found.Cost,
                KeptBytes(written), KeptBytes(found.Steps), order.ToString(), isReordered, accepted)
            : new SqlSearchedJoinPlan(selected, found.States, found.Evaluations, takenCost, order.ToString(), isReordered);
        // A restart needs every WHERE term the caller has left to the searched steps.
        SqlJoinPlan? fallback = null;
        if (KeptBytes(taken) != 0)
        {
            var bound = costBound(boundInputs, estimates);
            if (KeepsFirstInput(bound) && bound.FirstBinding == selected.FirstBinding)
            { bound = StartAtFirstInput(bound, null); }
            if (!SameBuffers(bound, selected))
            { fallback = bound with { Projections = [], Where = Combine(terms[moved..].ConvertAll(static term => term.Expression)) }; }
        }
        return searched with
        {
            Fallback = fallback, InputSizes = sizes,
            JoinedRows = SqlLinearJoinSearch.JoinedRows(graph) * passed,
            FittingCost = KeptBytes(taken) <= graph.Memory ? takenCost
                : SqlLinearJoinSearch.Cost(graph with { Memory = double.PositiveInfinity }, taken, exists),
        };

        bool IsLong(int input) => plan.Bindings[input].Source.Table is not { } table || TableSize(table, null) > SqlOuterSeekPath.AssumedRows;

        SqlLinearJoinResult Search(SqlLinearJoinGraph graph, int driver = -1)
        {
            var result = SqlLinearJoinSearch.Find(graph, isGreedy, cancellationToken, exists, driver);
            if (length == count) { return result; }
            var all = new SqlLinearJoinStep[count];
            result.Steps.CopyTo(all, 0);
            for (int input = 1, next = length; input < count; input++)
            { if ((group >> input & 1) == 0) { all[next++] = new(input, SqlLinearJoinSearch.Loop); } }
            return result with { Steps = all, Cost = SqlLinearJoinSearch.Price(graph, result.Steps, all.AsSpan(length), exists) };
        }

        ulong References(SqlBoundExpression? expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is null) { return 0; }
            if (expression is SqlBoundColumn column) { return 1ul << InputOf(column.Ordinal); }
            // The value of a virtual column belongs to its row, even a constant.
            if (expression is SqlBoundVirtualColumn generated) { return 1ul << InputOf(generated.Ordinal); }
            ulong needed = 0;
            if (expression is SqlBoundCase choice)
            {
                needed |= References(choice.Input) | References(choice.ElseResult);
                foreach (var branch in choice.Whens) { needed |= References(branch.Condition) | References(branch.Result); }
            }
            if (expression is SqlBoundLogical logical) { foreach (var operand in logical.Operands) { needed |= References(operand); } }
            if (expression is SqlBoundCoalesce coalesce) { foreach (var argument in coalesce.Arguments) { needed |= References(argument); } }
            foreach (var child in BoundChildren(expression)) { needed |= References(child); }
            return needed;
        }

        static bool IsLocal(ulong needed) => (needed & needed - 1) == 0;

        // A condition of the WHERE can join a table with an input that the search does not order, as a derived table.
        // Without an equality with the group the table stays behind that input, as if its ON held the condition.
        bool KeyIsOutside(SqlBoundExpression? condition, ulong bit)
        {
            bool isOutside = false;
            foreach (var term in SqlPredicateImplication.Conjuncts(condition))
            {
                if (InputsOf(term) is not { } needed || IsLocal(needed)) { continue; }
                if ((needed & ~(group | bit)) != 0) { isOutside = true; }
                else if (term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal }) { return false; }
            }
            return isOutside;
        }

        // The tables that a condition reads, or null when only the WHERE may check it.
        ulong? InputsOf(SqlBoundExpression term)
        {
            read.Clear();
            if (!SqlPlanner.JoinRestrictionColumns(term, read, plan.Columns)) { return null; }
            ulong needed = 0;
            bool hasArray = false;
            foreach (int ordinal in read)
            {
                needed |= 1ul << InputOf(ordinal);
                hasArray |= plan.Columns[ordinal].Type.Type == DatabaseType.Array;
            }
            // Two arrays with different types of elements do not compare, and only the comparison of two values says so.
            return hasArray && !IsLocal(needed) && ColumnEquality(term) is null ? null : needed;
        }

        // The tables whose values a condition compares with a value of an enclosing row, or null when the comparison can fail.
        ulong? OuterInputsOf(SqlBoundExpression term)
        {
            ulong needed = 0;
            return SqlPlanner.CannotFail(term, plan.Columns, CanFail) ? needed : null;

            // The comparison with an array can fail, see InputsOf.
            bool CanFail(int ordinal)
            {
                needed |= 1ul << InputOf(ordinal);
                return plan.Columns[ordinal].Type.Type == DatabaseType.Array;
            }
        }

        SqlBoundBinary? ColumnEquality(SqlBoundExpression term)
            => term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal, Left: SqlBoundColumn left, Right: SqlBoundColumn right } equality &&
                plan.Columns[left.Ordinal].Type.ElementType?.Type == plan.Columns[right.Ordinal].Type.ElementType?.Type ? equality : null;

        int InputOf(int ordinal) => SqlPlanner.InputOf(plan.Bindings, ordinal);

        string Name(int input) => plan.Bindings[input].Reference.Alias ?? plan.Bindings[input].Source.Name;

        // Equalities outside the group supply only the input of this step. In
        // particular, no equality of an optional input can restrict its preserved side.
        void DescribeStep(int inner, SqlJoinStep step)
        {
            ulong bit = 1ul << inner;
            var keys = HashKeys(step.Condition, plan, inner) ??
                SqlPlanner.HashKeys(step.Condition, plan.Bindings, plan.Columns, inner, fullFrame: true, allowFallibleKeys: true);
            hashes[inner] = keys;
            foreach (var term in SqlPredicateImplication.Conjuncts(step.Condition))
            {
                if (ColumnEquality(term) is not { } equality) { continue; }
                int left = ((SqlBoundColumn)equality.Left).Ordinal, right = ((SqlBoundColumn)equality.Right).Ordinal;
                if (InputOf(right) == inner) { (left, right) = (right, left); }
                if (InputOf(left) != inner || InputOf(right) == inner) { continue; }
                if (inner != 0) { (ownKeys[inner] ??= []).Add(equality); }
                else { equalities.Add(equality); }
                if (CanSeek(left, right, equality)) { givers[left] |= 1ul << InputOf(right); }
                // A direct projection of a stored key has no probe path of its
                // own, but the reference still ranges over the entire source key.
                if (ProjectedKeySize(right) is { } domain) { values[left] = ValuesOf(left, domain); }
                if (inner == 0) { continue; }
                if (IsKey(right)) { values[left] = ValuesOf(left, sizes[InputOf(right)]); }
                classes.Add(new([inner, InputOf(right)], [Math.Log(Values(left)), Math.Log(Values(right))], [2, 1]));
            }
            if (keys is null) { return; }
            if (inner == 0) { partners[inner] |= 2; return; }
            partners[inner] = bit - 1;
            if (keys.Computed && ownKeys[inner] is null)
            {
                double distinct = Math.Log(AssumedValues(sizes[inner]));
                classes.Add(new([inner, 0], [distinct, distinct], [2, 1]));
            }
        }

        double? ProjectedKeySize(int ordinal)
        {
            var binding = plan.Bindings[InputOf(ordinal)];
            if (binding.Source.Derived?.Query is not SqlSelectPlan { Source.Table: { } table } select ||
                select.Projections[ordinal - binding.Offset].ColumnOrdinal is not int source) { return null; }
            foreach (var index in _catalog.GetPlanningIndexes(table.ObjectId))
            {
                if (index is { IsUnique: true, Predicate: null, Posting: null, ColumnNames.Count: 1 } &&
                    string.Equals(index.ColumnNames[0], table.Columns[source].Name, StringComparison.OrdinalIgnoreCase))
                { return TableSize(table, null); }
            }
            return null;
        }

        SqlLinearJoinClass DescribeClass(List<int> members)
        {
            // Every value of the class is one of the values of its smallest key.
            double domain = double.PositiveInfinity;
            foreach (int ordinal in members) { if (IsKey(ordinal)) { domain = Math.Min(domain, sizes[InputOf(ordinal)]); } }
            var owners = new int[members.Count];
            var distinct = new double[members.Count];
            var links = new ulong[members.Count];
            for (int i = 0; i < members.Count; i++)
            {
                int ordinal = members[i];
                owners[i] = InputOf(ordinal);
                values[ordinal] = ValuesOf(ordinal, domain);
                // A column that has to equal a constant has one value left.
                distinct[i] = filters[owners[i]].Exists(term => term is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } && ComparedColumn(term) == ordinal)
                    ? 0 : Math.Log(values[ordinal]);
            }
            foreach (var equality in equalities)
            {
                int left = members.IndexOf(((SqlBoundColumn)equality.Left).Ordinal), right = members.IndexOf(((SqlBoundColumn)equality.Right).Ordinal);
                if (left < 0) { continue; }
                links[left] |= 1ul << right;
                links[right] |= 1ul << left;
            }
            return new(owners, distinct, links);
        }

        // The values that two tables compute for one equality, as two columns that nothing else compares. A hash finds them.
        SqlLinearJoinClass? ComputedClass(SqlBoundExpression term)
        {
            if (term is not SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality ||
                InputsOf(equality.Left) is not { } left || InputsOf(equality.Right) is not { } right ||
                left == right || !BitOperations.IsPow2(left) || !BitOperations.IsPow2(right)) { return null; }
            int first = BitOperations.TrailingZeroCount(left), second = BitOperations.TrailingZeroCount(right);
            partners[first] |= right;
            partners[second] |= left;
            return new([first, second], [LogValues(equality.Left, first), LogValues(equality.Right, second)], [2, 1]);

            double LogValues(SqlBoundExpression side, int input)
                => Math.Log(side is SqlBoundColumn column ? Values(column.Ordinal) : AssumedValues(sizes[input]));
        }

        double Values(int ordinal) => values[ordinal] != 0 ? values[ordinal] : values[ordinal] = ValuesOf(ordinal, double.PositiveInfinity);

        // Only an index is measured, so nothing reads the missing table of an input without storage.
        double ValuesOf(int ordinal, double domain)
        {
            int input = InputOf(ordinal);
            if (plan.Bindings[input].Source.Derived is SqlJoinOperand { Query: SqlJoinPlan joined })
            { return Math.Min(Math.Max(1, sizes[input]), GroupValues(joined, ordinal, domain, known, cancellationToken)); }
            return ColumnValues(plan.Bindings[input].Source.Table!, indexes[input], ColumnOf(input, ordinal), sizes[input], domain,
                known, cancellationToken);
        }

        bool IsKey(int ordinal)
        {
            int input = InputOf(ordinal);
            return LeadingIndex(indexes[input], ColumnOf(input, ordinal).Name, isKey: true) is not null;
        }

        SqlCatalogColumn ColumnOf(int input, int ordinal) => plan.Bindings[input].Source.Columns[ordinal - plan.Bindings[input].Offset];

        void Give(int ordinal, int other, SqlBoundBinary equality)
        {
            ulong giver = 1ul << InputOf(other);
            partners[InputOf(ordinal)] |= giver;
            if (CanSeek(ordinal, other, equality)) { givers[ordinal] |= giver; }
        }

        bool CanSeek(int ordinal, int other, SqlBoundBinary equality)
        {
            var column = plan.Columns[ordinal];
            return column.Type.ElementType?.Type == plan.Columns[other].Type.ElementType?.Type &&
                SqlPlanner.CanSeekJoinEquality(column.Type.Type, plan.Columns[other].Type.Type) &&
                (!SqlPlanner.IsText(column.Type) || plan.Bindings[InputOf(other)].Source.Derived is null &&
                    equality.Collation.Resolve(null) == (column.Collation ?? _catalog.DefaultCollation));
        }

        SqlLinearJoinInput Describe(int input, double cache, SqlStatementContext statement, double pagesInTable)
        {
            bool Covered(SqlCatalogIndex index) => Cover(plan.Bindings[input].Source, index, cancellationToken, out _) is not null;
            candidates[input] = [];
            if (plan.Bindings[input].Source.Table is not { } table)
            {
                double kept = sizes[input];
                foreach (var term in filters[input]) { kept *= Share(term, measured); }
                return new(sizes[input] * SqlLinearJoinSearch.ScanCost, kept, (few >> input & 1) != 0,
                    JoinBuildBytes(kept, plan.Bindings[input].EstimatedRowBytes), partners[input], []);
            }
            var definition = _definitions.Get(table, cancellationToken);
            int offset = plan.Bindings[input].Offset;
            var scan = ScanWork(table, sizes[input], cache, plan.Bindings[input].Source, cancellationToken);
            double rows = sizes[input], cost = scan.Work;
            ReadOnlySpan<int> counted = [];
            bool isFiltered = false;
            switch (inputs[input].Access)
            {
                case SqlOuterSeekPath outerSeek:
                    counted = definition.GetKey(outerSeek.Index.ColumnNames).Ordinals.AsSpan(0, outerSeek.Keys.Count);
                    if (outerSeek.IsUniqueKey) { rows = 1; }
                    else if (SampleKeys(table, outerSeek.Index, rows, known, cancellationToken) is { } shown &&
                        GroupRows(outerSeek.Index, shown, counted.Length) is > 0 and var matching) { rows = matching; }
                    else
                    {
                        foreach (int ordinal in counted) { rows /= Values(offset + ordinal); }
                        rows = Math.Clamp(rows, 1, SqlOuterSeekPath.AssumedRows);
                    }
                    cost = SqlLinearJoinSearch.SeekCost + rows * (Covered(outerSeek.Index)
                        ? SqlLinearJoinSearch.ScanCost : SqlLinearJoinSearch.FetchCost);
                    break;
                case SqlKeyedRowsPath keyed:
                    if (keyed is SqlKeyedIndexPath indexed)
                    { rows = Math.Min(rows, estimates[input]?.Count ?? EstimateEntries(table, indexed.Seek, cancellationToken)); }
                    rows = Math.Min(rows, SqlOuterSeekPath.AssumedRows);
                    cost = rows * SqlLinearJoinSearch.ScanCost;
                    isFiltered = true;
                    break;
                case SqlEmptyPath:
                    rows = cost = 0;
                    break;
                case SqlIndexSeekPath seek:
                    rows = Unique(seek) ? 1 : estimates[input]?.Count ?? EstimateEntries(table, seek, cancellationToken);
                    cost = RangeWork(table, seek, rows, Covered(seek.Index), statement, cancellationToken, cache).Work;
                    counted = Counted(seek);
                    break;
                default:
                    // The default row count of an unindexed input is no evidence
                    // of a large range. An in-memory scan has no page cost here.
                    if (pagesInTable > 1 && (double.IsFinite(cache) || estimates[input] is not null) &&
                        inputs[input].Access is SqlScanPath heap && scan.Misses is not null)
                    { inputs[input] = inputs[input] with { Access = heap with { Cost = scan.Evidence(heap.Cost?.Estimate) } }; }
                    // A seek that finds too large a part of the table is not used, but its range says how many rows are left.
                    if (plan.Inputs[input].Access is SqlIndexSeekPath refused)
                    {
                        rows = Math.Min(rows, EstimateEntries(table, refused, cancellationToken));
                        counted = Counted(refused);
                    }
                    break;
            }
            if (!isFiltered)
            {
                foreach (var term in filters[input])
                { if (ComparedColumn(term) is var ordinal && (ordinal < 0 || !counted.Contains(ordinal - offset))) { rows *= Share(term, measured); } }
            }
            bool isSmall = estimates[input] is { IsComplete: true, Count: <= 4 } || Unique(inputs[input].Access);

            var paths = new List<SqlLinearJoinIndex>();
            ulong corrected = 0;
            foreach (var index in indexes[input])
            {
                if (index.Posting is not null) { continue; }
                int[] ordinals = definition.GetKey(index.ColumnNames).Ordinals;
                int keys = 0;
                while (keys < ordinals.Length && givers[offset + ordinals[keys]] != 0) { keys++; }
                if (keys == 0) { continue; }
                string? proof = index.Predicate is null ? null
                    : provenPaths?.Find(path => path.InnerBinding == input && ReferenceEquals(path.Index, index))?.Proof ??
                        (inputs[input].Access is SqlPartialIndexSeekPath partial && ReferenceEquals(partial.Index, index) ? partial.Proof : null);
                if (index.Predicate is not null && proof is null) { continue; }
                var given = new ulong[keys];
                var fetched = new double[keys];
                // The index shows how many rows one key finds, a small table is not worth that look. Columns of one row can
                // depend on each other as a city and its postal code do. A key that several tables put together need not exist.
                var sample = sizes[input] > assumedValues && !(index.IsUnique && ordinals.Length == 1)
                    ? SampleKeys(table, index, sizes[input], known, cancellationToken) : null;
                double entries = sample?.Entries ??
                    (index.IsUnique ? sizes[input] : SeekableEntries(table, index, sizes[input], cancellationToken));
                ulong whole = ulong.MaxValue;
                for (int i = 0; i < keys; i++)
                {
                    given[i] = givers[offset + ordinals[i]];
                    whole &= given[i];
                    entries = whole != 0 && sample is not null && !(index.IsUnique && i == ordinals.Length - 1) &&
                        GroupRows(index, sample, i + 1) is > 0 and var matching ? matching : entries / Values(offset + ordinals[i]);
                    fetched[i] = entries;
                }
                if (index.IsUnique && keys == ordinals.Length)
                {
                    // A table that holds the whole key refers to one row. A key that several tables put together need not exist.
                    fetched[^1] = whole != 0 ? 1 : Math.Min(1, entries);
                    if (keys > 1 && index.Predicate is null)
                    {
                        for (ulong rest = whole & ~corrected; rest != 0; rest &= rest - 1)
                        { conditions.Add(new(1ul << input | rest & (~rest + 1), LogKeyShare(input, ordinals, BitOperations.TrailingZeroCount(rest)))); }
                        corrected |= whole;
                    }
                }
                candidates[input].Add((index, ordinals, proof));
                bool covered = Covered(index);
                SqlLoopRead? read = null;
                if (!_catalog.DisableReadOrder && !isRepeated && (sizes[input] >= walkSearchRows || double.IsFinite(cache)))
                {
                    double pages = OwnerPages(table, covered ? index : null);
                    double density = Math.Min(1, pages / Math.Max(1, sizes[input]));
                    double changes = covered ? density : sizes[input] < sampleThreshold ? 1 :
                        Math.Max(density, ObserveRange(table, new(index, SqlKeySet.All), false, 0, statement, cancellationToken, sample).Changes);
                    read = new(sizes[input], pages, cache, changes);
                }
                paths.Add(new(given, fetched, covered) { Read = read });
            }
            return new(cost, rows, isSmall, JoinBuildBytes(rows, plan.Bindings[input].EstimatedRowBytes), partners[input], [.. paths])
            { BuildShare = isRepeated && inputs[input].Access.GetType() == typeof(SqlScanPath) ? repeatedBuild : 1 };

            ReadOnlySpan<int> Counted(SqlIndexSeekPath seek) => definition.GetKey(seek.Index.ColumnNames).Ordinals
                .AsSpan(0, seek.Keys.Depth);
        }

        // Several equalities on the columns of one key find one row together. Their shares alone would say that the columns
        // have nothing to do with each other.
        double LogKeyShare(int input, int[] ordinals, int giver)
        {
            double share = -Math.Log(Math.Max(1, sizes[input]));
            foreach (int local in ordinals)
            {
                int ordinal = plan.Bindings[input].Offset + local;
                double most = Values(ordinal);
                foreach (var equality in ownKeys[input] ?? equalities)
                { if (Partner(equality, ordinal) is var other && other >= 0 && InputOf(other) == giver) { most = Math.Max(most, Values(other)); } }
                share += Math.Log(most);
            }
            return share;
        }

        // The memory for the rows that a join keeps, the first table and the ones behind an index are only read.
        double KeptBytes(SqlLinearJoinStep[] taken)
        {
            double kept = 0;
            for (int i = 1; i < count; i++) { if (taken[i].Method < 0) { kept += described[taken[i].Input].Bytes; } }
            return kept;
        }

        SqlJoinPlan Build(SqlLinearJoinStep[] taken)
        {
            var added = new SqlJoinStep[count - 1];
            ulong before = 1ul << taken[0].Input;
            for (int i = 1; i < count; i++)
            {
                var (inner, method) = taken[i];
                var access = method >= 0 ? PathOf(inner, method, before) : null;
                if ((group >> inner & 1) == 0 || inner == 0 && reverseRest && before == 2)
                {
                    var step = plan.Steps[Math.Max(0, inner - 1)];
                    // Invalid derived text restores the original ON, in this same direction.
                    if (inner == 0 && step is SqlWhereJoinStep where)
                    {
                        step = new SqlWhereJoinStep(where.Written with { Binding = 0, Access = null },
                            where.Condition, access, where.Text);
                    }
                    added[i - 1] = step with
                    { Binding = inner, Access = access, Hash = method == SqlLinearJoinSearch.Hash ? hashes[inner] : null };
                    before |= 1ul << inner;
                    continue;
                }
                var own = new List<SqlBoundExpression>();
                foreach (var (expression, needed) in crossing)
                { if ((needed >> inner & 1) != 0 && (needed & ~(before | 1ul << inner)) == 0) { own.Add(expression); } }
                var condition = Combine(own);
                SqlHashJoinPath? keys = null;
                if (fallible is not null && own.Exists(fallible.Contains))
                {
                    // If several written steps finish together, UNKNOWN at an earlier
                    // one must stop a later failing predicate just as FALSE would.
                    var safe = own.FindAll(term => !fallible.Contains(term));
                    if (method == SqlLinearJoinSearch.Hash && Combine(safe) is { } match)
                    {
                        keys = HashKeys(match, plan, inner) ?? HashKeys(match, plan, inner, fullFrame: true);
                    }
                    for (int j = 0; j < own.Count - 1; j++)
                    { own[j] = new SqlBoundBooleanTest(own[j], SqlTruthValue.True, false); }
                    condition = Combine(own);
                    if (keys is SqlComputedHashJoinPath computed) { keys = computed with { Residual = condition }; }
                }
                else if (method == SqlLinearJoinSearch.Hash)
                { keys = HashKeys(condition, plan, inner) ?? HashKeys(condition, plan, inner, fullFrame: true); }
                added[i - 1] = new SqlJoinStep(inner, condition is null ? SqlJoinType.Cross : SqlJoinType.Inner, condition, access) { Hash = keys };
                before |= 1ul << inner;
            }
            return plan with
            {
                Inputs = inputs,
                InputEstimates = estimates,
                Steps = added,
                FirstBinding = taken[0].Input,
                Where = remaining is null ? null : Combine(remaining),
            };
        }

        // An index step finds the rows of every enclosing row, and a path knows only equalities. So a comparison with the enclosing
        // row is checked as soon as its tables are joined. The WHERE follows the last step and checks all of them.
        SqlJoinStep[] CheckOuterRow(SqlJoinPlan join, List<(SqlBoundExpression Expression, ulong Inputs)> comparisons)
        {
            var added = join.Steps.CopyToArray();
            ulong joined = 1ul << join.FirstBinding, seen = 0;
            for (int i = 0; i < added.Length - 1; i++)
            {
                joined |= 1ul << added[i].Binding;
                // A correlated join finds the rows that it keeps of its first table when the first step has equalities and nothing else.
                bool isKept = i == 0 && added[0].Hash is null && IsWholeScan(inputs[join.FirstBinding].Access) &&
                    IsOuterKey(inputs[added[0].Binding].Access) && HashKeys(added[0].Condition, join, added[0].Binding) is not null;
                if (isKept || added[i].Hash is SqlComputedHashJoinPath || added[i].Kind == SqlJoinType.LeftOuter) { continue; }
                var ready = comparisons.FindAll(term => (term.Inputs & ~joined) == 0 && (seen == 0 || (term.Inputs & ~seen) != 0));
                seen = joined;
                if (ready.Count == 0) { continue; }
                added[i] = added[i] with
                { Condition = Combine([.. SqlPredicateImplication.Conjuncts(added[i].Condition), .. ready.ConvertAll(static term => term.Expression)]) };
            }
            return added;
        }

        SqlJoinIndexPath PathOf(int inner, int number, ulong before)
        {
            var (index, ordinals, proof) = candidates[inner][number];
            var outers = new List<int>();
            var columns = new List<SqlCatalogColumn>();
            foreach (int local in ordinals)
            {
                int ordinal = plan.Bindings[inner].Offset + local;
                int giver = -1;
                foreach (var equality in ownKeys[inner] ?? equalities)
                {
                    int other = Partner(equality, ordinal);
                    if (other >= 0 && (before >> InputOf(other) & 1) != 0 && CanSeek(ordinal, other, equality)) { giver = other; break; }
                }
                if (giver < 0) { break; }
                outers.Add(giver);
                columns.Add(plan.Columns[ordinal]);
            }
            return proof is null ? new SqlJoinIndexPath(inner, index, outers, columns) : new SqlPartialJoinIndexPath(inner, index, outers, columns, proof);
        }

        static int Partner(SqlBoundBinary equality, int ordinal)
        {
            int left = ((SqlBoundColumn)equality.Left).Ordinal, right = ((SqlBoundColumn)equality.Right).Ordinal;
            return left == ordinal ? right : right == ordinal ? left : -1;
        }
    }

    // The columns that equalities connect, directly or over other columns.
    private static IEnumerable<List<int>> ConnectedColumns(List<SqlBoundBinary> equalities)
    {
        var connected = new Dictionary<int, List<int>>();
        foreach (var equality in equalities)
        {
            var left = Of(((SqlBoundColumn)equality.Left).Ordinal);
            var right = Of(((SqlBoundColumn)equality.Right).Ordinal);
            if (ReferenceEquals(left, right)) { continue; }
            if (left.Count < right.Count) { (left, right) = (right, left); }
            foreach (int ordinal in right) { left.Add(ordinal); connected[ordinal] = left; }
        }
        foreach (var (ordinal, members) in connected) { if (members[0] == ordinal) { yield return members; } }

        List<int> Of(int ordinal)
        {
            if (!connected.TryGetValue(ordinal, out var members)) { connected.Add(ordinal, members = [ordinal]); }
            return members;
        }
    }

    // The column that a condition compares with something else than a column, or minus one.
    private static int ComparedColumn(SqlBoundExpression term) => term switch
    {
        SqlBoundBinary
        {
            Operator: SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or
                SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual,
        } comparison => (comparison.Left, comparison.Right) switch
        {
            (SqlBoundColumn, SqlBoundColumn) => -1,
            (SqlBoundColumn column, _) => column.Ordinal,
            (_, SqlBoundColumn column) => column.Ordinal,
            _ => -1,
        },
        SqlBoundBetween { LowOperand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundIn { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundInSubquery { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundQuantifiedComparison { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundQuantifiedArrayComparison { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundLike { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundIsNull { Operand: SqlBoundColumn column } => column.Ordinal,
        SqlBoundColumn column => column.Ordinal,
        SqlBoundBooleanTest test => ComparedColumn(test.Operand),
        SqlBoundUnary { Operator: SqlUnaryOperator.Not } unary => ComparedColumn(unary.Operand),
        _ => -1,
    };
}
