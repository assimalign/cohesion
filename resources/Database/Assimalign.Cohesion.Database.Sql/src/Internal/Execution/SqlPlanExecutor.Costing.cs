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
        ForceHeapForCoveredReads |= forceHeapForCoveredReads;
        var costed = CostStatement(plan, statement, cancellationToken);
        return costed is SqlNearestSelectPlan nearest ? ChooseNearest(nearest, statement, cancellationToken) : costed;
    }

    private SqlPlan CostStatement(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (StatementInput(plan) is SqlRelationPlan) { statement.Metrics.MeasureSelectReads(); }
        if (plan is SqlSelectPlan { Access: SqlEmptyPath }) { return plan; }
        if (plan is SqlSelectPlan { Access: SqlFullTextPath }) { return plan; }
        if (plan is SqlSelectPlan select)
        {
            if (select.IsDistinct && HasReadChoice(select))
            { return CostCore(select, statement, cancellationToken, new(ReferenceEqualityComparer.Instance), false); }
            // Scans and complete unique lookups are ready here. Other seeks
            // compete only after CostSelect has obtained the normal B-tree count.
            bool definitionChanged = false;
            if (ChooseSpatialAccess(select.Table, select.Where, select.Access, statement, cancellationToken, ref definitionChanged) is { } choice)
            { return ReferenceEquals(choice, select.Access) ? select : select with { Access = choice }; }
            // Rank the bounded alternatives. An index that supplies every value of the query
            // needs no heap fetch, and a complete one replaces the scan of the table.
            // A single ordered covering range needs neither a sort nor a heap fetch.
            if (select.Access is SqlIndexSeekPath { IsUniqueEquality: false } and
                not SqlOrderedIndexPath { Keys.Count: 1, Cost.Alternatives.Count: 1 })
            {
                var ranked = (SqlSelectPlan)CostCore(select, statement, cancellationToken,
                    new(ReferenceEqualityComparer.Instance), false);
                return ranked.Access is not SqlSpatialPath && FindCoveredAccess(ranked, cancellationToken) is { } leaf
                    ? ranked with { Access = leaf } : ranked;
            }
            if (FindCoveredAccess(select, cancellationToken) is { } covered)
            {
                plan = select with { Access = covered };
                // An included shape can supply both operands of && at the leaf.
                // Cost that range too when it competes with a spatial index.
                if (!MayUseSpatial(select.Where) || !HasSpatialIndex(_catalog.GetPlanningIndexes(select.Table.ObjectId)))
                { return plan; }
            }
        }
        if (plan is SqlSelectPlan { Access: SqlScanPath and not SqlKeyedIndexPath } ||
            plan is SqlSelectPlan { Access: SqlIndexSeekPath { Cost: null, IsUniqueEquality: true } }) { return plan; }
        // CTAS costs its source during execution under the enclosing statement's decision.
        bool canSpill = (ValueSpillMode == SqlValueSpillMode.Unbound ? plan.ValueSpillMode != SqlValueSpillMode.None : CanSpillValues)
            && _definitions is { StatementMemoryBudget: >= 262144, Engine.TempSpace: not null } &&
            (StatementInput(plan) is SqlRelationPlan or SqlInsertSelectPlan || JoinedDml(plan));
        if (!plan.ContainsRecursion)
        { return CostCore(plan, statement, cancellationToken, new(ReferenceEqualityComparer.Instance), canSpill); }
        var relations = new RecursiveRelations();
        var costed = CostCore(plan, statement, cancellationToken, relations, canSpill);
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

    // Once independent values are available, a one-shot level can compare join orders.
    // A repeated level already chose its order at binding and only updates its keys.
    // So does a level beside a recursive query, whose readers are counted for that order.
    [Flags]
    private enum QueryKeys : byte { Unbound = 0, FixedOrder = 1, StoredView = 2, SinglePass = 4 }

    // Without a map of relations, the plan names costed relations and keeps them.
    private SqlPlan CostCore(SqlPlan plan, SqlStatementContext statement, CancellationToken cancellationToken,
        Dictionary<SqlDerivedRelation, SqlDerivedRelation>? relations, bool canSpill,
        bool repeated = false, QueryKeys queryKeys = QueryKeys.Unbound, bool readsAll = false)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        cancellationToken.ThrowIfCancellationRequested();
        bool definitionChanged = false;
        bool inputCanSpill = canSpill && InputCanSpill(plan);
        // Beside a recursive query a join reads one row at a time in its written order, so a
        // LIMIT ends it. The join of a write has no LIMIT.
        bool fixedOrder = (queryKeys & QueryKeys.FixedOrder) != 0 || relations is RecursiveRelations && !readsAll;
        bool spatialFilter = plan switch
        {
            SqlSelectPlan select => MayUseSpatial(select.Where),
            SqlJoinPlan join => MayUseSpatial(join.Where),
            _ => false,
        };
        var costed = plan switch
        {
            SqlDistinctOnPlan p => p.Input is SqlSelectPlan { Access: SqlOrderedIndexPath } scan
                ? p with { Input = CostSelect(scan, p) }
                : p with { Input = (SqlRelationPlan)Rewrite(p.Input) },
            SqlSelectPlan p => CostSelect(p),
            SqlLockRowsPlan p => p with { Input = p.Input is SqlJoinPlan locked ? CostJoin(locked, lockedRead: true)
                : p.Input is SqlSelectPlan single ? CostSelect(single, lockedRead: true) : (SqlRelationPlan)Rewrite(p.Input) },
            SqlUpdatePlan p => p with { Access = Choose(p.Table, p.Access), Source = RewriteDmlSource(p.Source) },
            SqlDeletePlan p => p with { Access = Choose(p.Table, p.Access), Source = RewriteDmlSource(p.Source) },
            SqlMergePlan p => p with
            {
                Source = RewriteDmlSource(p.Source)!,
                Actions = relations is null ? p.Actions : RewriteActions(p.Actions),
            },
            SqlJoinPlan p => CostJoin(p),
            SqlRowScanPlan p when p.Body is not null || p.Queries.Count != 0 => p with
            {
                Queries = RewriteQueries(p.Queries),
                Body = p.Body is { } body ? body with { Query = RewriteQuery(body.Query, canSpill) } : null,
            },
            SqlWindowAggregatePlan p => p with { Input = Rewrite(p.Input) },
            SqlGroupPlan p => CostGroup(p),
            SqlSubqueryPlan p when (queryKeys & QueryKeys.StoredView) == 0 && DeferredTerm(p.Input, p.Queries) is { } term => p with
            {
                Input = Ready(p.Input, out bool ready),
                Queries = RewriteQueries(p.Queries),
                Deferred = ready ? null : new(term, repeated, inputCanSpill),
            },
            SqlCorrelatedSubqueryPlan p when (queryKeys & QueryKeys.StoredView) == 0 && DeferredTerm(p.Input, p.Queries) is { } term => p with
            {
                Input = Ready(p.Input, out bool ready),
                Queries = RewriteQueries(p.Queries),
                Deferred = ready ? null : new(term, repeated, inputCanSpill),
            },
            SqlSubqueryPlan p => p with { Input = Rewrite(p.Input), Queries = RewriteQueries(p.Queries) },
            SqlCorrelatedSubqueryPlan p => p with
            {
                Input = p.Input is SqlGroupPlan group ? group with { Input = Rewrite(group.Input) } :
                    p.Queries.Exists(ObservableChild)
                        ? CostCore(p.Input, statement, cancellationToken, relations, inputCanSpill,
                            repeated, queryKeys | QueryKeys.SinglePass, readsAll) : Rewrite(p.Input),
                Queries = RewriteQueries(p.Queries),
            },
            SqlSetOperationPlan p => RewriteSet(p),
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

        SqlSetOperationPlan RewriteSet(SqlSetOperationPlan set) => set with
        {
            Operands = [.. set.Operands.MapToArray(q => q with { Query = Rewrite(BoundUnionOperand(set, q.Query)) })],
        };

        // A few entries found without the values of the subqueries are cheaper
        // to check directly. The subqueries still run and supply the residual.
        SqlPlan Ready(SqlPlan child, out bool ready)
        {
            var result = ShortInput(child);
            ready = result is not null;
            return result ?? (repeated ? Rewrite(child) : NameRelations(child));

            SqlPlan? ShortInput(SqlPlan plan) => plan switch
            {
                SqlSelectPlan p when Short(p.Table, p.Access, p.Source) is { } seek => p with { Access = seek },
                SqlUpdatePlan { Source: null } p when Short(p.Table, p.Access) is { } seek => p with { Access = seek },
                SqlDeletePlan { Source: null } p when Short(p.Table, p.Access) is { } seek => p with { Access = seek },
                SqlGroupPlan p when ShortInput(p.Input) is { } input => p with { Input = input },
                SqlWindowAggregatePlan p when ShortInput(p.Input) is { } input => p with { Input = input },
                SqlLockRowsPlan p when ShortInput(p.Input) is SqlRelationPlan input => p with { Input = input },
                SqlDistinctOnPlan p when ShortInput(p.Input) is SqlRelationPlan input => p with { Input = input },
                _ => null,
            };

            SqlIndexSeekPath? Short(SqlCatalogTable table, SqlAccessPath path, SqlRelationSource source = default)
                => path is SqlIndexSeekPath { Keys: { Count: <= 16, IsAll: false } } seek &&
                    ChooseFor(source, table, seek) is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: <= 16 } } counted
                    ? counted : null;
        }

        SqlPlan RewriteQuery(SqlPlan child, bool childCanSpill, bool correlated = false, bool storedView = false)
        {
            var rewritten = child is SqlSelectPlan { Access: SqlScanPath and not SqlKeyedIndexPath and not SqlOuterSeekPath { Fallback: SqlIndexSeekPath } } scan &&
                    !MayUseSpatial(scan.Where) && !scan.IsDistinct ||
                child is SqlSelectPlan { Access: SqlIndexSeekPath { Cost: null, IsUniqueEquality: true } }
                    ? child : CostCore(child, statement, cancellationToken, relations, childCanSpill, repeated || correlated,
                        storedView ? QueryKeys.StoredView : queryKeys);
            return rewritten is SqlNearestSelectPlan nearest ? ChooseNearest(nearest, statement, cancellationToken) : rewritten;
        }

        IReadOnlyList<SqlSubqueryBinding> RewriteQueries(IReadOnlyList<SqlSubqueryBinding> queries)
            => queries.Count == 0 ? queries : queries.MapToArray(query => query with
            {
                // IN (SELECT ...) has the files of its statement, also when it runs for each row.
                Query = RewriteQuery(BoundSubquery(query), query.Kind == SqlSubqueryKind.Set ? canSpill : inputCanSpill && RunsWithFiles(query), query.IsCorrelated),
            });

        // The queries of the actions wait for no other query of the statement.
        IReadOnlyList<SqlMergeActionPlan> RewriteActions(IReadOnlyList<SqlMergeActionPlan> actions)
            => actions.Exists(action => action.Queries.Count != 0)
                ? actions.MapToArray(action => action with { Queries = RewriteQueries(action.Queries) }) : actions;

        // The rows of a relation are kept under its object. A level that is costed later names the same objects as the others.
        SqlPlan NameRelations(SqlPlan level) => level switch
        {
            SqlJoinPlan p => NameJoinRelations(p),
            SqlUpdatePlan { Source: { } source } p => p with { Source = source with { Associations = NameJoinRelations(source.Associations) } },
            SqlDeletePlan { Source: { } source } p => p with { Source = source with { Associations = NameJoinRelations(source.Associations) } },
            SqlMergePlan p => p with
            {
                Source = p.Source with { Associations = NameJoinRelations(p.Source.Associations) },
                Actions = RewriteActions(p.Actions),
            },
            SqlGroupPlan p => p with { Input = NameRelations(p.Input) },
            SqlWindowAggregatePlan p => p with { Input = NameRelations(p.Input) },
            SqlLockRowsPlan p => p with { Input = (SqlRelationPlan)NameRelations(p.Input) },
            SqlDistinctOnPlan p => p with { Input = (SqlRelationPlan)NameRelations(p.Input) },
            _ => level,
        };

        SqlJoinPlan NameJoinRelations(SqlJoinPlan join) => join with
        {
            Bindings = join.Bindings.MapToArray(binding => binding.Source.Derived is { } derived
                ? binding with { Source = new SqlRelationSource(RewriteRelation(derived)) } : binding),
            Groups = join.Groups is { } groups ? groups.With(NameJoinRelations(groups.Plan)) : null,
        };

        SqlDerivedRelation RewriteRelation(SqlDerivedRelation relation)
        {
            if (!relations!.TryGetValue(relation, out var rewritten))
            {
                // A stored view binds against its own catalog image. Keep its scans
                // through nested query levels, including when a list becomes available.
                rewritten = relation with
                {
                    Query = RewriteQuery(relation.Query, inputCanSpill, storedView: relation.CatalogView is not null),
                };
                relations.Add(relation, rewritten);
            }
            return rewritten;
        }

        SqlRecursiveUnionPlan RewriteRecursion(SqlRecursiveUnionPlan union)
        {
            // The recursive term reads the last iteration through this relation. It has no costs.
            var working = union.Working with { };
            relations![union.Working] = working;
            return union with
            {
                Working = working,
                Anchor = union.Anchor with { Query = Rewrite(union.Anchor.Query) },
                Recursive = union.Recursive with { Query = Rewrite(union.Recursive.Query) },
            };
        }

        SqlDmlSource? RewriteDmlSource(SqlDmlSource? source)
            => source is null ? null : source with
            {
                Associations = (SqlJoinPlan)CostCore(source.Associations, statement, cancellationToken, relations, inputCanSpill,
                    repeated, queryKeys, readsAll: true),
            };

        SqlGroupPlan CostGroup(SqlGroupPlan grouping)
        {
            if (UsesGrouping(grouping) && !fixedOrder && (queryKeys & QueryKeys.StoredView) == 0 &&
                relations is not RecursiveRelations)
            {
                if (grouping.Input is SqlSelectPlan scan && HasReadChoice(scan) && InspectGroupInput(grouping, ordered: true))
                { return grouping with { Input = ChooseGroupRead(scan, CostSelect(scan), grouping, statement, cancellationToken) }; }
                if (grouping.Input is SqlJoinPlan join && HasReadChoice(join, grouping) && InspectGroupInput(grouping, ordered: true))
                { return grouping with { Input = CostJoin(join, grouping) }; }
            }
            if (grouping is { Keys.Count: 0, Input: SqlSelectPlan
                { Access: SqlIndexSeekPath { IsUniqueEquality: false } and not SqlOrderedIndexPath,
                  Where: not null, Table.ClusteredIndex: null } input } && !fixedOrder &&
                !MayUseSpatial(input.Where) && grouping is not SqlGroupingSetsPlan)
            { return grouping with { Input = CostSelect(input, aggregate: grouping) }; }
            return grouping with { Input = Rewrite(grouping.Input) };
        }

        SqlSelectPlan CostSelect(SqlSelectPlan select, SqlDistinctOnPlan? distinctOn = null,
            bool lockedRead = false, SqlGroupPlan? aggregate = null)
        {
            if (select.Access is SqlEmptyPath) { return select; }
            var chosen = MayUseSpatial(select.Where) && UniqueEquality(select.Access) is { } unique ? unique :
                select.Access switch
                {
                    SqlCoveredIndexPath leaf => leaf.Seek with { Cost = new([]) { Estimate = Probe(select.Table, leaf.Seek) } },
                    SqlOrderedIndexPath ordered => ChooseOrdered(select, ordered, distinctOn, lockedRead),
                    _ => ChooseFor(select.Source, select.Table, select.Access, aggregate: aggregate),
                };
            chosen = ChooseSpatialAccess(select.Table, select.Where, chosen, statement, cancellationToken, ref definitionChanged) ?? chosen;
            if (select.Access is SqlCoveredIndexPath covered && chosen is SqlIndexSeekPath seek)
            { chosen = covered with { Seek = seek }; }
            var ranked = ReferenceEquals(chosen, select.Access) ? select : select with { Access = chosen };
            return select.IsDistinct && (queryKeys & QueryKeys.SinglePass) == 0 && (queryKeys & QueryKeys.StoredView) == 0 && relations is not RecursiveRelations
                ? ChooseGroupRead(select, ranked, null, statement, cancellationToken) : ranked;
        }

        SqlAccessPath ChooseOrdered(SqlSelectPlan select, SqlOrderedIndexPath original, SqlDistinctOnPlan? distinctOn, bool lockedRead)
        {
            SqlIndexSeekPath best = original;
            BTreeRangeCount? bestCount = null;
            double bestWork = double.PositiveInfinity;
            ReadPrice bestPrice = default;
            double fullWork = double.PositiveInfinity, perRow = 0;
            SqlAccessPath? full = null;
            BTreeRangeCount? fullCount = null;
            // A first-of-group scan can stop on the requested group. Without group
            // cardinality statistics its row-count target is a lower bound on that work.
            double window = select.IsDistinct ? double.PositiveInfinity : CostCount(distinctOn?.Limit ?? select.Limit, double.PositiveInfinity)
                + CostCount(distinctOn?.Offset ?? select.Offset, 0);
            double sortWindow = distinctOn is null ? window : double.PositiveInfinity;
            bool compareFull = window > 0 && double.IsFinite(window) && select.Where is not null && distinctOn is null;
            // A read that must not start over has no try. It keeps the estimate of an early end.
            if (compareFull && (lockedRead || (queryKeys & QueryKeys.SinglePass) != 0 || !Repeatable(select, null)))
            { compareFull = false; }
            var alternatives = original.Cost!.Alternatives;
            var counts = new BTreeRangeCount?[alternatives.Count];
            BTreeRangeCount? total = null;
            bool totalProbed = false;
            for (int i = 0; i < alternatives.Count; i++)
            {
                var alternative = alternatives[i];
                counts[i] = Probe(select.Table, alternative);
                // An unconditional index has one entry for each row, so a complete count of all
                // entries is the table's. An estimate is not: a seek and a table are sampled differently.
                if (alternative.Keys.IsAll && alternative.Index is { Predicate: null, Posting: null } && counts[i] is { IsComplete: true })
                {
                    total = counts[i];
                    totalProbed = true;
                }
            }
            for (int i = 0; i < alternatives.Count; i++)
            {
                var candidate = alternatives[i];
                var count = counts[i];
                if (count is null) { continue; }
                double rows = count.Value.Count;
                double visits = candidate is SqlOrderedIndexPath ? Math.Min(rows, window / ResidualSelectivity(candidate)) : rows;
                // A completely counted small table retains the four-to-one random
                // fetch price and its bounded sort comparison.
                bool covered = Covers(select.Source, candidate);
                bool small = candidate.Keys.Count <= 16 && count.Value.IsComplete && rows > 16 && Total() is { IsComplete: true };
                var price = small ? default : RangeWork(select.Table, candidate, rows, covered, statement, cancellationToken, CachePages);
                double work = (small ? covered ? visits : visits * 4 :
                    price.Work * (visits / Math.Max(1, rows)) / SqlLinearJoinSearch.ScanCost) +
                    (candidate is SqlOrderedIndexPath ? 0 : SortWork(rows, sortWindow, small));
                double totalWork = compareFull && visits < rows
                    ? small ? covered ? rows : rows * 4 : price.Work / SqlLinearJoinSearch.ScanCost
                    : work;
                if (totalWork < fullWork)
                { full = candidate; fullWork = totalWork; fullCount = count; }
                if (work < bestWork || work == bestWork && Prefer(candidate, best))
                {
                    best = candidate; bestCount = count; bestWork = work; bestPrice = price;
                    perRow = totalWork / Math.Max(rows, 1);
                }
            }
            if (bestCount is null) { return original; }
            if (bestCount.Value.Count > 16 || best.Keys.Count > 16)
            {
                total = Total();
                // An unbounded unconditional index proves the same candidate population
                // as the table, so its estimate also permits comparing full-scan work.
                if (total is { } observed)
                {
                    double size = TableSize(select.Table, observed);
                    var scanPrice = ScanWork(select.Table, size, CachePages, select.Source, cancellationToken);
                    double scanWork = scanPrice.Work / SqlLinearJoinSearch.ScanCost + SortWork(size, sortWindow, observed.IsComplete);
                    if (scanWork < bestWork) { return new SqlScanPath { Cost = scanPrice.Evidence(total) }; }
                    if (compareFull && scanWork < fullWork)
                    { fullWork = scanWork; full = new SqlScanPath { Cost = scanPrice.Evidence(total) }; }
                }
            }
            if (compareFull && perRow > 0 && best is SqlOrderedIndexPath ordered && full is not null &&
                !ReferenceEquals(best, full) && Uncounted(select, best, cancellationToken,
                    fullCount is { IsComplete: true } ? full as SqlIndexSeekPath : null))
            {
                if (full is SqlIndexSeekPath seek) { full = seek with { Cost = new([]) { Estimate = fullCount } }; }
                var trial = new ReadTrial(new(null, null, true, ordered.Reverse, 0), select with { Access = full },
                    fullWork / perRow, window);
                return ordered with { Cost = bestPrice.Evidence(bestCount), Strategy = trial };
            }
            return best with { Cost = bestPrice.Evidence(bestCount) };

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
                // A sibling's count estimates selectivity relative to the entire table.
                double fraction = known is null ? 1 : Math.Min(1, knownRows / Math.Max(1, Total() is { } size ? TableSize(select.Table, size) : assumedRows));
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
                int ordinal = ComparedColumn(term);
                if (ordinal < 0) { return false; }
                return path.Keys.Covers(path.Index, select.Table.Columns[ordinal].Name);
            }

            static int? ComparisonColumn(SqlBoundBinary binary)
                => binary.Left is SqlBoundColumn left && binary.Right is SqlBoundConstant or SqlBoundParameter ? left.Ordinal
                    : binary.Right is SqlBoundColumn right && binary.Left is SqlBoundConstant or SqlBoundParameter ? right.Ordinal : null;
        }

        // The spatial comparison extends the actual first count up to the posting
        // sum. An estimate in place of that lower bound could decide it prematurely.
        bool SpatialComparison(SqlCatalogTable table, SqlIndexSeekPath? seek)
            => spatialFilter && seek is { Keys.Count: 1 } && HasSpatialIndex(_catalog.GetPlanningIndexes(table.ObjectId));

        BTreeRangeCount? Probe(SqlCatalogTable table, SqlIndexSeekPath? seek)
            => ProbeRange(table, seek, statement, cancellationToken, ref definitionChanged,
                SpatialComparison(table, seek) ? 512 : null);

        bool Covers(SqlRelationSource source, SqlIndexSeekPath seek)
            => Cover(source, seek.Index, cancellationToken, out _) is not null;

        SqlAccessPath Choose(SqlCatalogTable table, SqlAccessPath path) => ChooseFor(default, table, path);

        SqlAccessPath ChooseFor(SqlRelationSource relation, SqlCatalogTable table, SqlAccessPath path,
            double cache = -1, SqlGroupPlan? aggregate = null)
        {
            if (cache < 0) { cache = CachePages; }
            if (path is SqlKeyedIndexPath keyed)
            {
                var source = ChooseFor(relation, table, keyed.Seek, cache);
                return source is SqlEmptyPath ? source : keyed.WithSource(source);
            }
            if (path is SqlOuterSeekPath { IsUniqueKey: false, Fallback: SqlIndexSeekPath constant } outer)
            {
                // Each run counts the entries of its own key and compares. A few rows need no comparison.
                var other = ChooseFor(relation, table, constant, cache);
                return other is SqlIndexSeekPath { Keys.Count: 1, Cost.Estimate: { IsComplete: true, Count: <= SqlOuterSeekPath.AssumedRows } }
                    ? other : outer with { Fallback = other };
            }
            if (path is not SqlIndexSeekPath original || original.Cost?.Estimate is not null) { return path; }
            var alternatives = original.Cost?.Alternatives;
            // A complete unique equality has at most one candidate, without I/O or new metadata.
            if (alternatives is null && original.IsUniqueEquality) { return path; }
            SqlIndexSeekPath best = original;
            BTreeRangeCount? bestCount = Probe(table, original);
            bool covered = Covers(relation, original);
            var bestPrice = bestCount is { } first
                ? RangeWork(table, original, first.Count, covered, statement, cancellationToken, cache)
                : new ReadPrice(double.PositiveInfinity);
            double work = bestPrice.Work;
            while (alternatives is not null)
            {
                foreach (var candidate in alternatives)
                {
                    // One unique key needs no competitor. Once a short range has
                    // been counted, a long list would spend more on descents alone.
                    if (best.IsUniqueEquality) { break; }
                    if (bestCount is { IsComplete: true, Count: <= 16 } &&
                        candidate.Keys.Count * SqlLinearJoinSearch.SeekCost > work) { continue; }
                    if (ReferenceEquals(candidate, original) || Probe(table, candidate) is not { } count) { continue; }
                    bool supplied = Covers(relation, candidate);
                    var price = RangeWork(table, candidate, count.Count, supplied, statement, cancellationToken, cache);
                    double cost = price.Work;
                    if (cost < work || cost == work && Prefer(candidate, best))
                    { best = candidate; bestCount = count; work = cost; covered = supplied; bestPrice = price; }
                }
                if (original.Cost is not SqlListAccessCost lists || !ReferenceEquals(alternatives, lists.Alternatives) ||
                    best.IsUniqueEquality || best.Keys.Count <= 16 && bestCount is { IsComplete: true, Count: <= 16 }) { break; }
                var evaluator = ExecutionEvaluator(null, cancellationToken);
                var candidates = new List<SqlIndexSeekPath>();
                foreach (var index in lists.Pending)
                {
                    var keys = SqlPlanner.SharedPrefix(table, index, candidates.Count == 0 ? null : candidates[0],
                        candidates, lists.Where, lists.Offset) ?? SqlKeySetBuilder.Build(table, index, lists.Offset,
                        lists.Where, evaluator, _catalog.DefaultCollation, cancellationToken, _definitions.StatementMemoryBudget);
                    if (keys.Count == 0) { return SqlEmptyPath.Instance; }
                    if (!keys.IsAll) { candidates.Add(new(index, keys)); }
                }
                alternatives = candidates;
            }
            if (bestCount is null) { return original; }
            // One range of a covering index never reads more than the whole index.
            if (!(covered && best.Keys.Count == 1) &&
                (bestCount.Value.Count > SqlOuterSeekPath.AssumedRows || best.Keys.Count > 16) &&
                Probe(table, null) is { } total)
            {
                double size = TableSize(table, total);
                bool direct = !covered && size >= sampleThreshold &&
                    aggregate?.Input is SqlSelectPlan input && relation.Reads is { } reads &&
                    !ForceHeapForCoveredReads && !_definitions.ForceSelectRetentionBasePath &&
                    reads.Predicate(input.Where) is { Complete: true } &&
                    CanReadAggregates(aggregate, reads, out _) &&
                    !aggregate.Aggregates.Exists(static call => call.Function is SqlSumFunction { IsFloating: true });
                var scanPrice = ScanWork(table, size, cache, relation, cancellationToken, direct);
                bool scan = covered
                    ? work > SqlLinearJoinSearch.SeekCost + scanPrice.Work
                    : total.IsComplete && best.Keys.Count <= 16
                    ? bestCount.Value.Count > SqlOuterSeekPath.AssumedRows && bestCount.Value.Count * 4 >= total.Count
                    : !SpatialComparison(table, best) && work >= scanPrice.Work;
                if (scan) { return new SqlScanPath { Cost = scanPrice.Evidence(total) }; }
            }
            return best with { Cost = bestPrice.Evidence(bestCount) };

        }

        SqlAccessPath ChooseInput(SqlRelationSource source, SqlAccessPath path, double cache)
            => ChooseFor(source, source.Table!, path, cache);

        // Keep the search callback's capture out of the ordinary one/two-input path.
        SqlJoinPlan? TrySearchJoin(SqlJoinPlan join, SqlGroupPlan? grouping, bool order)
        {
            Func<SqlJoinInput[], BTreeRangeCount?[], SqlJoinPlan> cost = (inputs, estimates) =>
                CostJoin(join with { Inputs = inputs, InputEstimates = estimates });
            return SearchFlatJoin(join, ChooseInput, Probe, cost, canSpill, cancellationToken, grouping, order, statement);
        }

        // The flat form finds the rows of a group by the keys of the rows before it. The other form computes each group once.
        // Sizes are estimates, and a table that no key reaches is certain. So a group that the flat form would read again and
        // again is computed once, unless the flat form takes less than half. Any other group has to save a fifth.
        SqlJoinPlan ChooseJoinForm(SqlJoinPlan join, SqlJoinGroups groups, SqlGroupPlan? grouping, bool lockedRead)
        {
            var flat = CostJoin(join with { Groups = null }, grouping, lockedRead);
            var (flatCost, flatFits) = FormCost(flat);
            bool areReadAgain = groups.AreReadAgain(flat);
            if (flatCost <= comparedFormCost || double.IsNaN(flatCost) && !areReadAgain) { return flat; }
            var whole = CostJoin(groups.Apply(join), grouping, lockedRead);
            var (wholeCost, wholeFits) = FormCost(whole);
            return (areReadAgain ? !(flatFits < wholeFits / 2) : wholeCost < flatCost * 0.8) ? whole : flat;
        }

        SqlJoinPlan CostJoin(SqlJoinPlan join, SqlGroupPlan? grouping = null, bool lockedRead = false)
        {
            if (join.IsEmpty) { return join; }
            if (join.Groups is { } groups) { return ChooseJoinForm(join, groups, grouping, lockedRead); }
            // A search baseline supplies already-chosen inputs and observed counts. The
            // ordinary path, including its closure layout, remains the original coster.
            if (join.InputEstimates is null && relations is not null) { join = NameJoinRelations(join); }
            if (join.Steps.Count == 0) { return join; }
            if (HasLateralLoop(join)) { return join; }
            // In a fixed order only how a stored input finds its rows is a choice.
            if (fixedOrder)
            {
                return join.Tree is not null ? join : join with
                {
                    Inputs = join.Inputs.MapToArray((input, i) => join.Bindings[i].Source.Table is { } table
                        ? input with { Access = ChooseFor(join.Bindings[i].Source, table, input.Access) } : input),
                };
            }
            if (join.InputEstimates is null && join.Tree is null && join.Bindings.Count <= SqlLinearJoinSearch.RelationLimit &&
                !ShortJoin(join) && TrySearchJoin(join, grouping, !readsAll && !lockedRead && (queryKeys & QueryKeys.SinglePass) == 0 &&
                    (queryKeys & QueryKeys.StoredView) == 0 && !MayUseSpatial(join.Where)) is { } searched)
            {
                if (MayUseSpatial(searched.Where))
                {
                    var chosen = searched.Inputs.CopyToArray();
                    ChooseSpatialJoinInputs(searched, chosen, searched.Steps, searched.FirstBinding, statement, cancellationToken, ref definitionChanged);
                    searched = searched with { Inputs = chosen };
                }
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
                            fullFrame: true, allowFallibleKeys: true) : null);
                    normalized.Add(step, step with { Hash = keys });
                }
                var normalizedSteps = join.Steps.MapToArray(step => normalized[step]);
                join = join with { Steps = normalizedSteps };
                return join with { Tree = root.ReplaceSteps(normalized) };
            }
            var inputs = join.Inputs.MapToArray((input, i) => join.InputEstimates is null && join.Bindings[i].Source.Table is { } table
                ? input with { Access = MayUseSpatial(join.Where, join.Bindings[i].Offset, table.Columns.Count) &&
                    UniqueEquality(input.Access) is { } unique ? unique : ChooseFor(join.Bindings[i].Source, table, input.Access) } : input);
            BTreeRangeCount?[]? estimates = null;
            bool[]? estimated = null;
            var steps = join.Steps.CopyToArray();
            int first = join.FirstBinding;
            // Put a counted empty side first. Keep the actual seek in the plan so a
            // detached index or a later snapshot never turns an observation into a proof.
            if (steps.Length == 1 && steps[0].Kind == SqlJoinType.Inner &&
                inputs[1 - first].Access is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: 0 } })
            {
                first = 1 - first;
                steps[0] = steps[0] with { Access = null };
                return join with { Inputs = inputs, Steps = steps, FirstBinding = first };
            }
            // How many rows a key of an enclosing row has is not known. A few rows that each lead to one row of that table are.
            if (steps[0].Access?.Reverse is { } reverse && UniqueProbe(reverse) &&
                inputs[1 - first].Access is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: <= SqlOuterSeekPath.AssumedRows } })
            {
                first = 1 - first;
                steps[0] = steps[0] with { Access = reverse };
            }
            if (steps[0] is { Kind: SqlJoinType.Inner, Access.Alternatives: { Count: > 1 } alternatives } initial &&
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
                    => InputRows(join, 1 - candidate.InnerBinding, inputs[1 - candidate.InnerBinding].Access,
                            GetEstimate(1 - candidate.InnerBinding), cancellationToken) *
                        (1 + Math.Log2(InputRows(join, candidate.InnerBinding, inputs[candidate.InnerBinding].Access,
                            GetEstimate(candidate.InnerBinding), cancellationToken) + 1)) *
                        (Cover(join.Bindings[candidate.InnerBinding].Source, candidate.Index, cancellationToken, out _) is null
                            ? 1 : SqlLinearJoinSearch.ScanCost / SqlLinearJoinSearch.FetchCost);
            }
            for (int i = 0; i < steps.Length; i++)
            {
                var step = steps[i];
                // These steps cannot benefit from cardinality estimates or a hash build.
                int inner = i == 0 && first == 1 ? 0 : step.Binding;
                if (inputs[inner].Access is SqlEmptyPath) { continue; }
                bool shortInner =
                    inputs[inner].Access is SqlIndexSeekPath { Cost.Estimate: { IsComplete: true, Count: <= SqlOuterSeekPath.AssumedRows } } &&
                    (i == 0 && (steps.Length == 1 || !UniqueProbe(step.Access)) ||
                        i > 0 && step.Access is not null && !UniqueProbe(step.Access));
                if (!shortInner && (UniqueProbe(step.Access) || step.Access is not null && i > 0) || i == 0 && UniqueInput(first)) { continue; }
                var keys = HashKeys(step.Condition, join, inner);
                if (keys is null)
                {
                    // Keep the flat probe stream and its WHERE timing. A
                    // computed build uses a frame with the original bound ordinals.
                    if (step.Access is null && (step is SqlWhereJoinStep ||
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
                if (!shortInner && step.Access is not null && outerCount is null) { continue; }
                var innerCount = GetEstimate(inner);
                // A row source supplies a work estimate, never a storage probe or byte bound.
                double outerRows = i == 0 ? InputRows(join, first, inputs[first].Access, outerCount, cancellationToken) : 4096;
                // Search can reuse an unprobed constant unique seek. Zero or one row
                // both keep this pair on the old loop/probe path, never a new hash build.
                double innerRows = join.InputEstimates is not null && UniqueInput(inner) ? 1
                    : InputRows(join, inner, inputs[inner].Access, innerCount, cancellationToken);
                // A unique per-row seek wins; broad/unindexed equijoins compare build+probe work
                // with nested candidates. Keep tiny pairs on their allocation-free loop path.
                double nestedWork = step.Access is null ? outerRows * innerRows
                    : outerRows * (1 + Math.Log2(innerRows + 1));
                if (shortInner)
                {
                    // Read the small set once. If the partner has an index, start here
                    // and use it. Otherwise a hash probe costs less than a tree descent.
                    if (i == 0 && step.Kind == SqlJoinType.Inner && innerRows < outerRows &&
                        step.Access?.Alternatives is { } choices && ReverseProbe(choices, first) is { } probe)
                    {
                        first = inner;
                        steps[i] = step with { Access = probe };
                        continue;
                    }
                    if (outerRows <= SqlOuterSeekPath.AssumedRows)
                    {
                        steps[i] = step with { Access = null };
                        continue;
                    }
                }
                else if (step.Access is not null && innerCount is { IsComplete: true, Count: <= 16 } ||
                    nestedWork <= 4 * (outerRows + innerRows)) { continue; }
                // A key of an enclosing row can have more rows than assumed. An input of known, small size is kept instead.
                if (i == 0 && step.Kind == SqlJoinType.Inner && outerRows < innerRows &&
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
            if (join.InputEstimates is null && MayUseSpatial(join.Where))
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
                            SqlEmptyPath => new(0, true, 0, 0),
                            _ => Probe(table, inputs[binding].Access as SqlIndexSeekPath),
                        } : null;
                }
                return estimates[binding];
            }

            static SqlJoinIndexPath? ReverseProbe(IReadOnlyList<SqlJoinIndexPath> paths, int binding)
            {
                SqlJoinIndexPath? best = null;
                foreach (var path in paths)
                {
                    if (path.InnerBinding != binding) { continue; }
                    if (UniqueProbe(path)) { return path; }
                    if (best is null || best.OuterOrdinals.Count < path.OuterOrdinals.Count) { best = path; }
                }
                return best;
            }

            bool UniqueInput(int binding) => inputs[binding].Access is SqlIndexSeekPath seek &&
                seek.IsUniqueEquality;
        }
    }

    // The price of a join that is cheaper than a look at its other form.
    private const double comparedFormCost = 1000;

    // The price of a join with the prices of the groups that it computes, the second one with memory for all of their rows.
    // NaN without a search.
    private static (double Cost, double Fitting) FormCost(SqlJoinPlan plan)
    {
        if (plan is not SqlSearchedJoinPlan searched) { return (double.NaN, double.NaN); }
        double cost = searched.SearchCost, fitting = searched.FittingCost;
        foreach (var binding in plan.Bindings)
        {
            if (binding.Source.Derived is not SqlJoinOperand { Query: SqlJoinPlan group }) { continue; }
            var (groupCost, groupFitting) = FormCost(group);
            cost += groupCost;
            fitting += groupFitting;
        }
        return (cost, fitting);
    }

    private static int Sample(int i, int count) => count <= 16 ? i : (int)((long)i * (count - 1) / 15);

    // In a long NOT IN the gaps vary with the spacing of the literals. Sample
    // the excluded points instead, within the same (usually non-NULL) domain.
    private static bool ExcludesPoints(SqlKeyRange[] ranges)
    {
        for (int i = 1; i < ranges.Length; i++)
        {
            if (!new SqlKeyRange(ranges[i - 1].End, ranges[i].Start).IsPoint) { return false; }
        }
        return true;
    }

    // A descent and the first fetch are random. Following the range costs about 4/3
    // of a scanned row on the 200,000-row heap. A point still costs 11 + 13.
    // In linear-search units a random point is 11 + 13 and a scanned row is 5.
    // Contiguous fetches break even near 3/4 of the table, separated runs near 2/3.
    // An entry of a covering index costs as much as a scanned row and fetches nothing.
    // A long membership residual also costs work for every row visited, on either
    // path. Cap the allowance so even very long lists give way to a dense scan.
    private const double maximumListWork = 48;

    private static double KeyWork(SqlIndexSeekPath seek, double rows, bool covered, double changes = -1)
    {
        int ranges = seek.Keys.Count;
        double first = covered ? 0 : Math.Min(rows, ranges);
        // A short interval and an unsampled whole index have no evidence
        // of locality. Longer bounded runs amortize the initial fetch.
        double sequential = covered ? SqlLinearJoinSearch.ScanCost :
            changes >= 0 ? AdjacentFetch + changes * (ScatteredFetch - AdjacentFetch) :
            seek.Keys.IsAll || rows < walkSearchRows ? SqlLinearJoinSearch.FetchCost : SqlLinearJoinSearch.ScanCost * 1.5;
        double work = (seek.Keys.IsAll ? 0 : ranges * SqlLinearJoinSearch.SeekCost) + first * SqlLinearJoinSearch.FetchCost +
            (rows - first) * sequential;
        if (ranges <= 16) { return work; }
        // Normalize the two prices to the same scan unit for comparisons across indexes.
        double residual = Math.Min(maximumListWork, (ranges - 16) / 8d);
        return (work + rows * residual) * SqlLinearJoinSearch.ScanCost / (SqlLinearJoinSearch.ScanCost + residual);
    }

    private long TableSize(SqlCatalogTable table, BTreeRangeCount? count)
        => count is { IsComplete: true } all ? all.Count :
            FullRangeIndex(_catalog.GetPlanningIndexes(table.ObjectId)) is { } index && TryResolveSeekTree(table, index, out var tree)
                ? Math.Max(count?.Count ?? 0, tree.EstimateRange(IndexKeyRange.All)) : assumedRows;

    private static bool Prefer(SqlIndexSeekPath candidate, SqlIndexSeekPath best)
    {
        if (candidate.Keys.EqualityCount != best.Keys.EqualityCount) { return candidate.Keys.EqualityCount > best.Keys.EqualityCount; }
        if (candidate.Keys.HasRange != best.Keys.HasRange) { return candidate.Keys.HasRange; }
        if (candidate.Index.IsUnique != best.Index.IsUnique) { return candidate.Index.IsUnique; }
        return string.Compare(candidate.Index.Name, best.Index.Name, StringComparison.OrdinalIgnoreCase) < 0;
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
        var description = seek?.Index ?? FullRangeIndex(_catalog.GetPlanningIndexes(table.ObjectId));
        if (description is null || !TryResolveSeekTree(table, description, out var tree)) { return null; }
        if (seek is not null && seek.Keys.AllUnique(description))
        { return new(seek.Keys.Count, true, 0, 0); }
        var ordinals = seek is null ? null : _definitions.Get(table, cancellationToken).GetKey(description.ColumnNames).Ordinals;
        int ranges = seek?.Keys.Count ?? 1;
        // An explicit entry limit asks for a lower bound across all ranges.
        int samples = entryLimit is null ? Math.Min(16, ranges) : ranges;
        var intervals = seek?.Keys.Ranges;
        bool complement = samples < ranges && intervals is not null && ExcludesPoints(intervals);
        if (complement) { ranges--; }
        int entries = entryLimit ?? 512, pages = Math.Max(32, (entries + 15) / 16);
        long rows = 0;
        bool complete = !complement && samples == ranges;
        int examined = 0, visited = 0;
        for (int i = 0; i < samples; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int position = samples == ranges ? i : Sample(i, ranges);
            if (!complement && seek is not null && seek.Keys.UniquePoint(description, position)) { rows++; continue; }
            var range = complement ? new SqlKeyRange(intervals![position].End, intervals[position + 1].Start).Physical()
                : seek is null ? IndexKeyRange.All : BuildSeekRange(table, seek, ordinals!, position);
            BTreeRangeCount part = default;
            if (examined < entries && visited < pages)
            {
                part = tree.CountRange(statement.Snapshot, range, entries - examined, pages - visited, cancellationToken);
                examined += part.EntriesExamined;
                visited += part.PagesVisited;
            }
            complete &= part.IsComplete;
            if (entryLimit is not null && !complete) { rows += part.Count; break; }
            rows += part.IsComplete || seek is null || entryLimit is not null ? part.Count :
                Math.Max(part.Count, tree.EstimateRange(range));
        }
        rows = rows * ranges / samples;
        if (complement)
        {
            var domain = new SqlKeyRange(intervals![0].Start, intervals[^1].End);
            rows = Math.Max(0, tree.EstimateRange(domain.Physical()) - rows);
        }
        var count = new BTreeRangeCount(rows, complete, examined, visited);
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
                    if (size != sizes[i] && (size >= 2 * sizes[i] || 2 * size <= sizes[i])) { return false; }
                }
                observed = count;
            }
            if (observed != plan.InputEstimates![i]) { return false; }
            if (plan.InputSizes is { } prices && plan.Bindings[i].Source.Table is { } table)
            {
                double pages = OwnerPages(table);
                // The compact vector is used only when every owner fits on one page.
                double previous = prices.Length == probes.Length ? Math.Min(1, pages) : prices[i + probes.Length];
                if (pages != previous && (pages >= 2 * previous || 2 * pages <= previous)) { return false; }
            }
        }
        return true;
    }

    // Never execute count expressions during costing: volatile/deferred values
    // initialize once at execution. Fixed integers and supplied parameters are safe.
    private static double CostCount(SqlRowCount? count, double absent)
    {
        if (count is null) { return absent; }
        return count.KnownCount is { } known ? known : double.PositiveInfinity;
    }

    // The count was taken for the chosen access path, which can differ from the one in the plan.
    private double InputRows(SqlJoinPlan plan, int index, SqlAccessPath access, BTreeRangeCount? count, CancellationToken cancellationToken)
    {
        if (access is SqlEmptyPath) { return 0; }
        if (Unique(access)) { return 1; }
        if (IsOuterKey(access)) { return count?.Count ?? SqlOuterSeekPath.AssumedRows; }
        // A range probe already includes its estimate. A scan can still be a lower bound.
        if (access is SqlIndexSeekPath && count is { } range) { return range.Count; }
        var source = plan.Bindings[index].Source;
        return source.Table is { } table ? TableSize(table, count) : DerivedRows(source, new(), cancellationToken).Rows;
    }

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
