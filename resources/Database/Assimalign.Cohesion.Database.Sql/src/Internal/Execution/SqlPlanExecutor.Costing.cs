using System;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Optional test observation; ordinary statements retain no additional counters.
    internal static Action<BTreeRangeCount>? CostProbeCompleted { get; set; }
    // A smaller ceiling can be exercised without affecting parallel statements.
    internal static readonly AsyncLocal<int> SpatialProbeEntryLimit = new();
    internal static Action<SqlSearchedJoinPlan>? JoinSearchCompleted { get; set; }

    // Costing follows binding, so ordinary unique lookups allocate neither a cost context nor
    // a probe. All counts are statement-local observations, never catalog statistics.
    internal SqlPlan Cost(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        bool forceHeapForCoveredReads = false)
    {
        var costed = CostStatement(plan, statement, cancellationToken, forceHeapForCoveredReads);
        return costed is SqlNearestSelectPlan nearest ? ChooseNearest(nearest, statement, cancellationToken) : costed;
    }

    private SqlPlan CostStatement(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        bool forceHeapForCoveredReads)
    {
        if (StatementInput(plan) is SqlRelationPlan) { statement.Metrics.MeasureSelectReads(); }
        // LockRows requires heap identities and normalized join leaves. Preserve the
        // same relation objects in WITH and its readers across this boundary.
        if (StatementInput(plan) is SqlLockRowsPlan) { return plan; }
        if (plan is SqlSelectPlan { Access: SqlFullTextPath }) { return plan; }
        if (plan is SqlSelectPlan select)
        {
            // Scans and complete unique lookups are ready here. Other seeks
            // compete only after CostSelect has obtained the normal B-tree count.
            bool definitionChanged = false;
            if (ChooseSpatialAccess(select.Table, select.Where, select.Access, statement, cancellationToken, ref definitionChanged) is { } choice)
            { return ReferenceEquals(choice, select.Access) ? select : select with { Access = choice }; }
            if (FindCoveredAccess(select, cancellationToken) is { } covered)
            {
                plan = select with { Access = forceHeapForCoveredReads ? covered with { FetchHeap = true } : covered };
                // An included shape can supply both operands of && at the leaf.
                // Cost that range too when it competes with a spatial index.
                if (!MayUseSpatial(select.Where) || !HasSpatialIndex(_catalog.GetPlanningIndexes(select.Table.ObjectId)))
                { return plan; }
            }
        }
        if (plan is SqlSelectPlan { Access: SqlScanPath } ||
            plan is SqlSelectPlan { Access: SqlIndexSeekPath { Cost: null, Index.IsUnique: true } unique } &&
                unique.EqualityValues.Count == unique.Index.ColumnNames.Count) { return plan; }
        // CTAS costs its source during execution under the enclosing statement's decision.
        bool canSpill = (ValueSpillMode == SqlValueSpillMode.Unbound ? plan.ValueSpillMode != SqlValueSpillMode.None : CanSpillValues)
            && _definitions is { StatementMemoryBudget: >= 262144, Engine.TempSpace: not null } &&
            StatementInput(plan) is SqlRelationPlan or SqlInsertSelectPlan;
        if (!plan.ContainsRecursion)
        { return CostCore(plan, statement, cancellationToken, new(ReferenceEqualityComparer.Instance), JoinedDml(plan), canSpill); }
        var relations = new RecursiveRelations();
        var costed = CostCore(plan, statement, cancellationToken, relations, JoinedDml(plan), canSpill);
        // A query that kept its plan names the relations it was bound to, and the rest of the
        // statement names costed ones. A recursive query must not run under two names.
        return relations.DefinitionChanged ? plan : costed;
    }

    // A join below grouping sets keeps its rows in memory, and so does one beside a query that waits for a row.
    private static bool InputCanSpill(SqlPlan plan) => plan switch
    {
        SqlGroupingSetsPlan or SqlCorrelatedSubqueryPlan => false,
        SqlSubqueryPlan query => !query.Queries.Exists(static query => query.IsCorrelated || query.IsDeferred),
        _ => true,
    };

    // EXISTS and a single value read the rows of a join directly, and the join has no temporary files then.
    private static bool RunsWithFiles(SqlSubqueryBinding query)
        => query is { Kind: SqlSubqueryKind.Scalar or SqlSubqueryKind.Exists, Query: not SqlJoinPlan };

    private SqlPlan CostCore(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        Dictionary<SqlDerivedRelation, SqlDerivedRelation> relations, bool retainedFrames, bool canSpill)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        cancellationToken.ThrowIfCancellationRequested();
        bool definitionChanged = false;
        bool inputCanSpill = canSpill && InputCanSpill(plan);
        var costed = plan switch
        {
            SqlDistinctOnPlan p => p.Input is SqlSelectPlan { Access: SqlOrderedIndexPath } scan
                ? p with { Input = CostSelect(scan, p) }
                : p with { Input = (SqlRelationPlan)Rewrite(p.Input) },
            SqlSelectPlan p => CostSelect(p),
            SqlUpdatePlan p => p with { Access = Choose(p.Table, p.Access), Source = RewriteDmlSource(p.Source) },
            SqlDeletePlan p => p with { Access = Choose(p.Table, p.Access), Source = RewriteDmlSource(p.Source) },
            SqlMergePlan p => p with
            {
                Source = RewriteDmlSource(p.Source)!,
                Actions = p.Actions.Exists(action => action.Queries.Count != 0)
                    ? p.Actions.MapToArray(action => action with { Queries = RewriteQueries(action.Queries) }) : p.Actions,
            },
            SqlRoutedJoinPlan p when relations is not RecursiveRelations => CostRoutedJoin(p),
            SqlJoinPlan p => CostJoin(p),
            SqlRowScanPlan p when p.Body is not null || p.Queries.Count != 0 => p with
            {
                Queries = RewriteQueries(p.Queries),
                Body = p.Body is { } body ? body with { Query = RewriteQuery(body.Query, canSpill) } : null,
            },
            SqlWindowAggregatePlan p => p with { Input = Rewrite(p.Input) },
            SqlGroupPlan p => p with { Input = Rewrite(p.Input) },
            SqlSubqueryPlan p => p with { Input = Rewrite(p.Input), Queries = RewriteQueries(p.Queries) },
            SqlCorrelatedSubqueryPlan p => p with { Input = Rewrite(p.Input), Queries = RewriteQueries(p.Queries) },
            SqlSetOperationPlan p => p with { Operands = [.. p.Operands.MapToArray(q => q with { Query = Rewrite(q.Query) })] },
            SqlRecursiveUnionPlan p => RewriteRecursion(p),
            SqlWithPlan p => p with { Input = Rewrite(p.Input), Relations = p.Relations.MapToArray(RewriteRelation) },
            SqlInsertSelectPlan p => p with { Source = Rewrite(p.Source) },
            _ => plan,
        };
        // Every rewrite here is optional. Discard earlier successful observations too:
        // join direction and hash selection must retain binding's path after invalidation.
        if (definitionChanged && relations is RecursiveRelations recursive) { recursive.DefinitionChanged = true; }
        return definitionChanged ? plan : costed;

        SqlPlan Rewrite(SqlPlan child) => RewriteQuery(child, inputCanSpill);

        SqlPlan RewriteQuery(SqlPlan child, bool childCanSpill)
        {
            var rewritten = child is SqlSelectPlan { Access: SqlScanPath and not SqlOuterSeekPath { Fallback: SqlIndexSeekPath } } scan &&
                    !MayUseSpatial(scan.Where) ||
                child is SqlSelectPlan { Access: SqlIndexSeekPath { Cost: null, Index.IsUnique: true } seek } &&
                    seek.EqualityValues.Count == seek.Index.ColumnNames.Count
                    ? child : CostCore(child, statement, cancellationToken, relations, retainedFrames, childCanSpill);
            return rewritten is SqlNearestSelectPlan nearest ? ChooseNearest(nearest, statement, cancellationToken) : rewritten;
        }

        IReadOnlyList<SqlSubqueryBinding> RewriteQueries(IReadOnlyList<SqlSubqueryBinding> queries)
            => queries.Count == 0 ? queries : queries.MapToArray(query => query with
            {
                // IN (SELECT ...) has the files of its statement, also when it runs for each row.
                Query = RewriteQuery(query.Query, query.Kind == SqlSubqueryKind.Set ? canSpill : inputCanSpill && RunsWithFiles(query)),
            });

        SqlDerivedRelation RewriteRelation(SqlDerivedRelation relation)
        {
            if (!relations.TryGetValue(relation, out var rewritten))
            {
                rewritten = relation with { Query = Rewrite(relation.Query) };
                relations.Add(relation, rewritten);
            }
            return rewritten;
        }

        SqlRecursiveUnionPlan RewriteRecursion(SqlRecursiveUnionPlan union)
        {
            // The recursive term reads the last iteration through this relation. It has no costs.
            var working = union.Working with { };
            relations[union.Working] = working;
            return union with
            {
                Working = working,
                Anchor = union.Anchor with { Query = Rewrite(union.Anchor.Query) },
                Recursive = union.Recursive with { Query = Rewrite(union.Recursive.Query) },
            };
        }

        SqlDmlSource? RewriteDmlSource(SqlDmlSource? source)
            => source is null ? null : source with { Associations = CostJoin(source.Associations, pinFirst: true) };

        SqlSelectPlan CostSelect(SqlSelectPlan select, SqlDistinctOnPlan? distinctOn = null)
        {
            var chosen = MayUseSpatial(select.Where) && UniqueEquality(select.Access) is { } unique ? unique :
                select.Access switch
                {
                    SqlCoveredIndexPath leaf => leaf.Seek with { Cost = new([]) { Estimate = Probe(select.Table, leaf.Seek) } },
                    SqlOrderedIndexPath ordered => ChooseOrdered(select, ordered, distinctOn),
                    _ => Choose(select.Table, select.Access),
                };
            chosen = ChooseSpatialAccess(select.Table, select.Where, chosen, statement, cancellationToken, ref definitionChanged) ?? chosen;
            if (select.Access is SqlCoveredIndexPath covered && chosen is SqlIndexSeekPath seek)
            { chosen = covered with { Seek = seek }; }
            return ReferenceEquals(chosen, select.Access) ? select : select with { Access = chosen };
        }

        SqlAccessPath ChooseOrdered(SqlSelectPlan select, SqlOrderedIndexPath original, SqlDistinctOnPlan? distinctOn = null)
        {
            SqlIndexSeekPath best = original;
            BTreeRangeCount? bestCount = null;
            double bestWork = double.PositiveInfinity;
            // A first-of-group scan can stop on the requested group. Without group
            // cardinality statistics its row-count target is a lower bound on that work.
            double window = select.IsDistinct ? double.PositiveInfinity : CostCount(distinctOn?.Limit ?? select.Limit, double.PositiveInfinity)
                + CostCount(distinctOn?.Offset ?? select.Offset, 0);
            double sortWindow = distinctOn is null ? window : double.PositiveInfinity;
            var alternatives = original.Cost!.Alternatives;
            var counts = new BTreeRangeCount?[alternatives.Count];
            for (int i = 0; i < alternatives.Count; i++) { counts[i] = Probe(select.Table, alternatives[i]); }
            BTreeRangeCount? total = null;
            bool totalProbed = false;
            for (int i = 0; i < alternatives.Count; i++)
            {
                var candidate = alternatives[i];
                var count = counts[i];
                if (count is null) { continue; }
                double rows = Estimate(count);
                // Retain the established four sequential-row units per random heap fetch.
                // A comparison costs one eighth of a sequential row. A bounded sorter
                // compares against its retained top-N window, but still reads all candidates.
                double work = candidate is SqlOrderedIndexPath
                    ? 4 * Math.Min(rows, window / ResidualSelectivity(candidate)) : 4 * rows + SortWork(rows, sortWindow);
                if (work < bestWork) { best = candidate; bestCount = count; bestWork = work; }
            }
            if (bestCount is null) { return original; }
            if (bestCount.Value.Count > 16)
            {
                total = Total();
                // An unbounded unconditional index proves the same candidate population
                // as the table, so its estimate also permits comparing full-scan work.
                bool wholeTable = best.Index.Predicate is null && best.EqualityValues.Count == 0 && best.Lower is null && best.Upper is null;
                if (total is { } observed && (observed.IsComplete || wholeTable) && Estimate(total) + SortWork(Estimate(total), sortWindow) < bestWork)
                { return new SqlScanPath { Cost = new([]) { Estimate = total } }; }
            }
            return best with { Cost = new([]) { Estimate = bestCount } };

            static double SortWork(double rows, double bound) => rows * Math.Log2(Math.Min(rows, bound) + 1) / 8;

            BTreeRangeCount? Total()
            {
                if (!totalProbed) { total = Probe(select.Table, null); totalProbed = true; }
                return total;
            }

            double ResidualSelectivity(SqlIndexSeekPath candidate)
            {
                if (select.Where is null || double.IsPositiveInfinity(window)) { return 1; }
                SqlIndexSeekPath? known = null;
                double knownRows = double.PositiveInfinity;
                for (int j = 0; j < alternatives.Count; j++)
                {
                    if (alternatives[j] is SqlOrderedIndexPath || counts[j] is not { IsComplete: true } exact) { continue; }
                    bool residualEvidence = alternatives[j].Index.Predicate is not null && candidate.Index.Predicate is null;
                    foreach (var term in SqlPredicateImplication.Conjuncts(select.Where))
                    { residualEvidence |= Covered(term, alternatives[j]) && !Covered(term, candidate); }
                    if (residualEvidence && exact.Count < knownRows) { known = alternatives[j]; knownRows = exact.Count; }
                }
                // An incomplete base probe proves at least 1,024 rows. Use that lower
                // bound rather than pretending a sibling's exact count is the table size.
                double fraction = known is null ? 1 : Math.Min(1, knownRows / Math.Max(1, Estimate(Total())));
                var enforced = Predicate(candidate);
                var counted = known is null ? null : Predicate(known);
                Span<byte> ranges = select.Table.Columns.Count <= 64 ? stackalloc byte[select.Table.Columns.Count] : new byte[select.Table.Columns.Count];
                ranges.Clear();
                foreach (var term in SqlPredicateImplication.Conjuncts(select.Where))
                {
                    if (Covered(term, candidate) || known is not null && Covered(term, known) ||
                        ImpliedBy(term, enforced) || ImpliedBy(term, counted)) { continue; }
                    // PostgreSQL src/include/utils/selfuncs.h:34-55. These are fallback
                    // estimates for residual restrictions, never stored statistics.
                    if (term is SqlBoundBinary binary)
                    {
                        if (binary.Operator == SqlBinaryOperator.Equal) { fraction *= 0.005; }
                        else if (binary.Operator is SqlBinaryOperator.LessThan or SqlBinaryOperator.LessOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual)
                        {
                            if (ComparisonColumn(binary) is int ordinal)
                            {
                                bool lower = binary.Operator is SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterOrEqual;
                                if (binary.Right is SqlBoundColumn) { lower = !lower; }
                                ranges[ordinal] |= lower ? (byte)2 : (byte)1;
                            }
                            else { fraction *= 1d / 3; }
                        }
                    }
                    else if (term is SqlBoundBetween { IsNegated: false }) { fraction *= 0.005; }
                    else if (term is SqlBoundLike { IsNegated: false }) { fraction *= 0.005; }
                }
                foreach (byte range in ranges)
                { fraction *= range == 3 ? 0.005 : range == 0 ? 1 : 1d / 3; }
                return Math.Max(double.Epsilon, fraction);
            }

            SqlBoundExpression? Predicate(SqlIndexSeekPath path) => path.Index.Predicate is null ? null
                : _definitions.GetIndexPredicate(select.Table, path.Index, cancellationToken);

            bool ImpliedBy(SqlBoundExpression term, SqlBoundExpression? predicate) => predicate is not null &&
                SqlPredicateImplication.Prove(term, [predicate], cancellationToken: cancellationToken) is not null;

            bool Covered(SqlBoundExpression term, SqlIndexSeekPath path)
            {
                int? ordinal = term is SqlBoundBinary binary && !SqlJsonbOperators.IsContainmentOrExistence(binary.Operator) ? ComparisonColumn(binary)
                    : term is SqlBoundBetween { IsNegated: false, IsSymmetric: false, LowOperand: SqlBoundColumn low, HighOperand: SqlBoundColumn high } && low.Ordinal == high.Ordinal ? low.Ordinal : null;
                if (ordinal is null) { return false; }
                string name = select.Table.Columns[ordinal.Value].Name;
                for (int key = 0; key < path.EqualityValues.Count; key++)
                { if (string.Equals(path.Index.ColumnNames[key], name, StringComparison.OrdinalIgnoreCase)) { return true; } }
                return (path.Lower is not null || path.Upper is not null) &&
                    string.Equals(path.Index.ColumnNames[path.EqualityValues.Count], name, StringComparison.OrdinalIgnoreCase);
            }

            static int? ComparisonColumn(SqlBoundBinary binary)
                => binary.Left is SqlBoundColumn left && binary.Right is SqlBoundConstant or SqlBoundParameter ? left.Ordinal
                    : binary.Right is SqlBoundColumn right && binary.Left is SqlBoundConstant or SqlBoundParameter ? right.Ordinal : null;
        }

        BTreeRangeCount? Probe(SqlCatalogTable table, SqlIndexSeekPath? seek)
            => ProbeRange(table, seek, statement, cancellationToken, ref definitionChanged);

        SqlAccessPath Choose(SqlCatalogTable table, SqlAccessPath path)
        {
            if (path is SqlOuterSeekPath { IsUniqueKey: false, Fallback: SqlIndexSeekPath constant } outer)
            {
                // Each run counts the entries of its own key and compares. A few rows need no comparison.
                var other = Choose(table, constant);
                return other is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: <= SqlOuterSeekPath.AssumedRows } } ? other
                    : outer with { Fallback = other };
            }
            if (path is not SqlIndexSeekPath { Cost: not { Estimate: not null } } original) { return path; }
            var alternatives = original.Cost?.Alternatives;
            // A complete unique equality has at most one candidate, without I/O or new metadata.
            if (alternatives is null && original.Index.IsUnique && original.EqualityValues.Count == original.Index.ColumnNames.Count)
            { return path; }
            SqlIndexSeekPath best = original;
            BTreeRangeCount? bestCount = Probe(table, original);
            foreach (var candidate in alternatives ?? [original])
            {
                if (ReferenceEquals(candidate, original)) { continue; }
                var count = Probe(table, candidate);
                if (count is null) { continue; }
                if (bestCount is null || Estimate(count) < Estimate(bestCount)) { best = candidate; bestCount = count; }
            }
            if (bestCount is null) { return original; }
            // Never mutate metadata on a cached view plan. A fresh seek owns this statement's evidence.
            best = best with { Cost = new([]) { Estimate = bestCount } };
            // Random row fetches cost more than a sequential read. Only an exact base count may
            // justify abandoning a seek; an incomplete probe is explicitly just a lower bound.
            if (bestCount.Value.Count > SqlOuterSeekPath.AssumedRows)
            {
                var total = Probe(table, null);
                if (total is { IsComplete: true } exact && bestCount.Value.Count * 4 >= exact.Count)
                { return new SqlScanPath { Cost = new([]) { Estimate = total } }; }
            }
            return best;
        }

        SqlJoinPlan CostRoutedJoin(SqlRoutedJoinPlan join)
        {
            // An INNER JOIN of three tables and more can start at any table. When it starts at another one and finds the rows of
            // the target by an index, it stays as it is. The search for the order of tables that the WHERE joins has compared a
            // start at each of them.
            var kind = join.Steps[0].Kind;
            var bound = kind == SqlJoinType.Inner && join.Steps.Count > 1 || kind != SqlJoinType.LeftOuter && HasWhereConditions(join)
                ? CostJoin(join) : null;
            if (bound is SqlSearchedJoinPlan { InputSizes: not null } ||
                bound is not null && bound.FirstBinding != join.Target && bound.Steps[0].Access is not null) { return bound; }
            var own = bound?.Inputs[join.Target].Access ?? Choose(join.Bindings[join.Target].Source.Table!, join.Inputs[join.Target].Access);
            var limited = FollowRoutes(join, own, Choose, (table, seek, most) =>
                ProbeRange(table, seek, statement, cancellationToken, ref definitionChanged, most), statement, cancellationToken);
            return bound is not null && limited.Inputs[limited.FirstBinding].Access is not SqlJoinKeysPath ? bound : CostJoin(limited);
        }

        // Keep the search callback's capture out of the ordinary one/two-input path.
        SqlJoinPlan? TrySearchJoin(SqlJoinPlan join, bool pinFirst)
        {
            Func<SqlJoinInput[], BTreeRangeCount?[], SqlJoinPlan> cost = (inputs, estimates) =>
                CostJoin(join with { Inputs = inputs, InputEstimates = estimates }, pinFirst);
            return !pinFirst && !retainedFrames && HasWhereConditions(join)
                ? SearchWhereOrder(join, Choose, Probe, cost, canSpill, cancellationToken)
                : SearchJoinOrder(join, pinFirst, Choose, Probe, cost, retainedFrames, cancellationToken);
        }

        SqlJoinPlan CostJoin(SqlJoinPlan join, bool pinFirst = false)
        {
            // A search baseline supplies already-chosen inputs and observed counts. The
            // ordinary path, including its closure layout, remains the original coster.
            if (join.InputEstimates is null)
            {
                join = join with { Bindings = join.Bindings.MapToArray(binding => binding.Source.Derived is { } derived
                    ? binding with { Source = new SqlRelationSource(RewriteRelation(derived)) } : binding) };
            }
            if (join.Steps.Count == 0) { return join; }
            if (HasLateralLoop(join)) { return join; }
            // Beside a recursive query a join reads one row at a time in its written order, so a
            // LIMIT ends it. Only how a stored input finds its rows is a choice.
            if (relations is RecursiveRelations && !pinFirst)
            {
                return join.Tree is not null ? join : join with
                {
                    Inputs = join.Inputs.MapToArray((input, i) => join.Bindings[i].Source.Table is { } table
                        ? input with { Access = Choose(table, input.Access) } : input),
                };
            }
            // The join starts at the rows that a result can contain. It has the place where a route has put it.
            bool startsAtKeys = join.Inputs.Count != 0 && join.Inputs[join.FirstBinding].Access is SqlJoinKeysPath;
            // Preserve the allocation/probe contract of one- and two-relation queries. Two tables that only
            // the WHERE joins have no order yet.
            if (join.InputEstimates is null && join.Bindings.Count >= (!pinFirst && HasWhereConditions(join) ? 2 : 3) && !startsAtKeys &&
                TrySearchJoin(join, pinFirst) is { } searched)
            {
                if (searched is SqlSearchedJoinPlan search) { JoinSearchCompleted?.Invoke(search); }
                // An earlier input can change while a later input's count is observed.
                // Invalidate the entire optional rewrite, including all memoized subplans.
                foreach (var binding in join.Bindings)
                { if (binding.Source.Table is { } table) { _ = HasCurrentDefinition(table, ref definitionChanged); } }
                return searched;
            }
            if (join.Tree is { } root)
            {
                var normalized = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
                var pending = new Stack<SqlJoinTree>();
                pending.Push(root);
                while (pending.TryPop(out var node))
                {
                    if (node.Step is not { } step) { continue; }
                    pending.Push(node.Left!);
                    pending.Push(node.Right!);
                    var (firstInner, lastInner) = node.Right!.LeafBounds();
                    var keys = step.Hash ?? (step.Access is null
                        ? SqlPlanner.HashKeys(step.Condition, join.Bindings, join.Columns, firstInner, lastInner,
                            fullFrame: true, allowFallibleKeys: !pinFirst) : null);
                    normalized.Add(step, step with { Hash = keys });
                }
                var normalizedSteps = join.Steps.MapToArray(step => normalized[step]);
                join = join with { Steps = normalizedSteps };
                return join with { Tree = root.ReplaceSteps(normalized) };
            }
            var inputs = join.Inputs.MapToArray((input, i) => join.InputEstimates is null && join.Bindings[i].Source.Table is { } table
                ? input with { Access = MayUseSpatial(join.Where, join.Bindings[i].Offset, table.Columns.Count) &&
                    UniqueEquality(input.Access) is { } unique ? unique : Choose(table, input.Access) } : input);
            BTreeRangeCount?[]? estimates = null;
            bool[]? estimated = null;
            var steps = join.Steps.CopyToArray();
            int first = join.FirstBinding;
            // How many rows a key of an enclosing row has is not known. A few rows that each lead to one row of that table are.
            if (!pinFirst && steps[0].Access?.Reverse is { } reverse && UniqueProbe(reverse) &&
                inputs[1 - first].Access is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: <= SqlOuterSeekPath.AssumedRows } })
            {
                first = 1 - first;
                steps[0] = steps[0] with { Access = reverse };
            }
            if (!pinFirst && !startsAtKeys && steps[0] is { Kind: SqlJoinType.Inner, Access.Alternatives: { Count: > 1 } alternatives } initial &&
                !UniqueProbe(initial.Access) && !UniqueInput(first) && GetEstimate(0) is not null && GetEstimate(1) is not null)
            {
                var chosen = initial.Access!;
                double bestCost = ProbeCost(chosen);
                foreach (var candidate in alternatives)
                {
                    double cost = ProbeCost(candidate);
                    if (cost < bestCost) { chosen = candidate; bestCost = cost; }
                }
                first = chosen.InnerBinding == 0 ? 1 : 0;
                steps[0] = initial with { Access = chosen };

                double ProbeCost(SqlJoinIndexPath candidate)
                    => Estimate(GetEstimate(candidate.InnerBinding == 0 ? 1 : 0)) *
                        (1 + Math.Log2(Estimate(GetEstimate(candidate.InnerBinding)) + 1));
            }
            for (int i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                // These steps cannot benefit from cardinality estimates or a hash build.
                if (UniqueProbe(step.Access) || step.Access is not null && i > 0 || i == 0 && UniqueInput(first)) { continue; }
                int inner = i == 0 && first == 1 ? 0 : step.Binding;
                var keys = HashKeys(step.Condition, join, inner);
                if (keys is null)
                {
                    // Keep the flat probe stream and its WHERE timing. A
                    // computed build uses a frame with the original bound ordinals.
                    if (!pinFirst && step.Access is null && (step is SqlWhereJoinStep ||
                        step.Condition is SqlBoundBinary { Operator: SqlBinaryOperator.Equal } equality &&
                        (equality.Left is not SqlBoundColumn || equality.Right is not SqlBoundColumn)) &&
                        SqlPlanner.HashKeys(step.Condition, join.Bindings, join.Columns, inner, fullFrame: true,
                            allowFallibleKeys: true) is { Computed: true } computed)
                    {
                        steps[i] = step with { Hash = computed };
                    }
                    continue;
                }
                var outerCount = i == 0 ? GetEstimate(first) : null;
                if (step.Access is not null && outerCount is null) { continue; }
                var innerCount = GetEstimate(inner);
                // A row source supplies a work estimate, never a storage probe or byte bound.
                double outerRows = i == 0 ? InputRows(join, first, outerCount) : 4096;
                // Search can reuse an unprobed constant unique seek. Zero or one row
                // both keep this pair on the old loop/probe path, never a new hash build.
                double innerRows = join.InputEstimates is not null && UniqueInput(inner) ? 1 : InputRows(join, inner, innerCount);
                // A unique per-row seek wins; broad/unindexed equijoins compare build+probe work
                // with nested candidates. Keep tiny pairs on their allocation-free loop path.
                double nestedWork = step.Access is null ? outerRows * innerRows
                    : outerRows * (1 + Math.Log2(innerRows + 1));
                if (step.Access is not null && innerCount is { IsComplete: true, Count: <= 16 } ||
                    nestedWork <= 4 * (outerRows + innerRows)) { continue; }
                // A key of an enclosing row can have more rows than assumed. An input of known, small size is kept instead.
                if (!pinFirst && i == 0 && step.Kind == SqlJoinType.Inner && outerRows < innerRows &&
                    !(innerCount is { IsComplete: true } && inputs[first].Access is SqlOuterSeekPath { IsUniqueKey: false }))
                {
                    first = inner;
                    inner = inner == 0 ? 1 : 0;
                    keys = HashKeys(step.Condition, join, inner)!;
                }
                steps[i] = step with { Access = null, Hash = keys };
            }
            // Only independent input reads use WHERE bounds. A per-outer-row
            // join probe still gets its key from the outer tuple.
            if (!pinFirst && MayUseSpatial(join.Where))
            {
                ChooseSpatialJoinInputs(join, inputs, steps, first, statement, cancellationToken, ref definitionChanged);
            }
            return join with { Inputs = inputs, Steps = steps, FirstBinding = first, InputEstimates = join.InputEstimates ?? estimates };

            BTreeRangeCount? GetEstimate(int binding)
            {
                if (join.InputEstimates is { } observed) { return observed[binding]; }
                estimates ??= new BTreeRangeCount?[join.Bindings.Count];
                estimated ??= new bool[join.Bindings.Count];
                if (!estimated[binding])
                {
                    estimated[binding] = true;
                    estimates[binding] = join.Bindings[binding].Source.Table is { } table
                        ? inputs[binding].Access switch
                        {
                            SqlIndexSeekPath { Cost.Estimate: { } count } => count,
                            SqlScanPath { Cost.Estimate: { } count } => count,
                            SqlJoinKeysPath keys => keys.Estimate,
                            _ => Probe(table, inputs[binding].Access as SqlIndexSeekPath),
                        } : null;
                }
                return estimates[binding];
            }

            static bool UniqueProbe(SqlJoinIndexPath? path) => path is { Index.IsUnique: true } access &&
                access.OuterOrdinals.Count == access.Index.ColumnNames.Count;

            bool UniqueInput(int binding) => inputs[binding].Access is SqlIndexSeekPath seek &&
                seek.Index.IsUnique && seek.EqualityValues.Count == seek.Index.ColumnNames.Count;
        }
    }

    private BTreeRangeCount? ProbeRange(SqlCatalogTable table, SqlIndexSeekPath? seek, SqlStatementContext statement,
        CancellationToken cancellationToken, ref bool definitionChanged, int? entryLimit = null)
    {
        // DROP detaches the directory entry; statement/snapshot reclamation fences retain
        // its pages. CountRange owns the tree read latch, including against rollback/pruning,
        // so this immutable key shape needs no transaction lock. Validate identities around
        // the observation instead. A changed definition invalidates only the estimate;
        // readers can still use their bound shape, and writes recheck during execution.
        if (!HasCurrentDefinition(table, ref definitionChanged)) { return null; }
        var description = seek?.Index ?? FullRangeIndex(_catalog.GetIndexes(table.ObjectId));
        if (description is null || !TryResolveSeekTree(table, description, out var tree)) { return null; }
        var range = seek is null ? IndexKeyRange.All : BuildSeekRange(table, seek,
            _definitions.Get(table, cancellationToken).GetKey(description.ColumnNames).Ordinals);
        // Scale the ordinary 512-entry, 32-page budget proportionally, keeping
        // the initial page allowance if the first probe ran out of pages.
        var count = entryLimit is int limit
            ? tree.CountRange(statement.Snapshot, range, limit, Math.Max(32, (limit + 15) / 16), cancellationToken)
            : tree.CountRange(statement.Snapshot, range, cancellationToken: cancellationToken);
        CostProbeCompleted?.Invoke(count);
        if (!HasCurrentDefinition(table, ref definitionChanged)) { return null; }
        return TryResolveSeekTree(table, description, out var current) && ReferenceEquals(tree, current) ? count : null;
    }

    private bool HasCurrentDefinition(SqlCatalogTable table, ref bool definitionChanged)
    {
        if (definitionChanged) { return false; }
        if (_catalog.TryGetTable(table.Schema, table.Name, out var current) && ReferenceEquals(table, current)) { return true; }
        definitionChanged = true;
        return false;
    }

    internal static SqlCatalogIndex? FullRangeIndex(IReadOnlyList<SqlCatalogIndex> indexes)
    {
        SqlCatalogIndex? best = null;
        for (int i = 0; i < indexes.Count; i++)
        {
            var index = indexes[i];
            if (index.Posting is not null || index.Predicate is not null) { continue; }
            int order = best is null ? -1 : Rank(index).CompareTo(Rank(best));
            if (order == 0) { order = string.Compare(index.Name, best!.Name, StringComparison.OrdinalIgnoreCase); }
            if (order < 0) { best = index; }
        }
        return best;

        static int Rank(SqlCatalogIndex index) => index.IsPrimaryKey ? 0 : index.IsUnique ? 1 : 2;
    }

    // Search saw one full-range observation per scan. The key fixes the table
    // and index descriptions, including the absence of any index. Re-open by
    // name for this statement, recheck attachment and let the caller check both
    // generations after the last probe. No catalog lock or retained tree handle.
    internal bool MatchesStatistics(SqlSearchedJoinPlan plan, string?[] probes, SqlStatementContext statement, CancellationToken token)
    {
        for (int i = 0; i < probes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            BTreeRangeCount? observed = null;
            if (probes[i] is { } name)
            {
                ulong owner = plan.Bindings[i].Source.Table!.ObjectId;
                if (!_indexManager.TryGetIndex(owner, name, out var tree)) { return false; }
                var count = tree.CountRange(statement.Snapshot, IndexKeyRange.All, cancellationToken: token);
                CostProbeCompleted?.Invoke(count);
                if (!_indexManager.TryGetIndex(owner, name, out var current) || !ReferenceEquals(tree, current)) { return false; }
                // A count that ends early is the same for every larger table.
                if (!count.IsComplete && plan.InputSizes is { } sizes)
                {
                    double size = tree.EstimateRange(IndexKeyRange.All);
                    if (size > 2 * sizes[i] || 2 * size < sizes[i]) { return false; }
                }
                observed = count;
            }
            if (observed != plan.InputEstimates![i]) { return false; }
        }
        return true;
    }

    // Never execute count expressions during costing: volatile/deferred values
    // initialize once at execution. Fixed integers and supplied parameters are safe.
    private static double CostCount(SqlRowCount? count, double absent)
    {
        if (count is null) { return absent; }
        if (count.Expression is null) { return count.Count; }
        object? value = count.Expression switch { SqlBoundConstant constant => constant.Value, SqlBoundParameter parameter => parameter.Value, _ => null };
        return value switch { sbyte n when n >= 0 => n, short n when n >= 0 => n, int n when n >= 0 => n, long n when n >= 0 => n, _ => double.PositiveInfinity };
    }

    private static double InputRows(SqlJoinPlan plan, int index, BTreeRangeCount? count)
        => plan.Bindings[index].Source.Derived?.Query is SqlRowScanPlan scan ? scan.Estimate : Estimate(count);

    private static double Estimate(BTreeRangeCount? count) => count is { } value
        ? value.IsComplete ? value.Count : Math.Max(1024, value.Count * 2) : 4096;

    private static SqlHashJoinPath? HashKeys(SqlBoundExpression? condition, SqlJoinPlan plan, int inner,
        int? lastInner = null, bool fullFrame = false)
        => SqlPlanner.HashKeys(condition, plan.Bindings, plan.Columns, inner, lastInner, fullFrame);

    // The costed relations of a statement that reads a recursive query.
    private sealed class RecursiveRelations : Dictionary<SqlDerivedRelation, SqlDerivedRelation>
    {
        internal RecursiveRelations() : base(ReferenceEqualityComparer.Instance) { }

        internal bool DefinitionChanged { get; set; }
    }
}
