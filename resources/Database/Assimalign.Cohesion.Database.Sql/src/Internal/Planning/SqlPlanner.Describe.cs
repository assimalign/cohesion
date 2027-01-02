using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private static string JoinSearchDetail(SqlJoinPlan plan)
    {
        if (plan is SqlHeuristicJoinPlan heuristic)
        {
            return $"; join_search={(heuristic.Accepted ? "greedy_connected" : "bound")}; collapse_limit={SqlLinearJoinSearch.ExactRelationLimit}; chosen_order={heuristic.ChosenOrder}; reordered={heuristic.Reordered.ToString().ToLowerInvariant()}; search_method=greedy_connected; search_states={heuristic.States}; search_pairs={heuristic.ComponentPairs}; search_cost_evaluations={heuristic.CostEvaluations}; search_scope=select";
        }
        if (plan is SqlSearchedJoinPlan searched)
        {
            return $"; join_search=exact_dp; collapse_limit={SqlLinearJoinSearch.ExactRelationLimit}; chosen_order={searched.ChosenOrder}; reordered={searched.Reordered.ToString().ToLowerInvariant()}; search_states={searched.States}; search_partitions={searched.Partitions}; search_scope=select";
        }
        if (plan.Steps.Count == 0) { return ""; }
        var order = plan.Tree is { } tree ? tree.Leaves().ToArray()
            : new[] { plan.FirstBinding }.Concat(plan.Steps.Select((step, i) => plan.InnerBinding(i))).ToArray();
        string names = string.Join(",", order.Select(i => plan.Bindings[i].Reference.Alias ?? plan.Bindings[i].Source.Name));
        // A bound normalized tree still has its written association/outer-join
        // normalization. This also covers MERGE above the heuristic relation limit.
        bool reordered = plan.Tree is null && !order.SequenceEqual(Enumerable.Range(0, plan.Bindings.Count));
        return $"; join_search=bound; chosen_order={names}; reordered={reordered.ToString().ToLowerInvariant()}";
    }

    // The same closed mapping supplies every emitted plan node. Tests enumerate the plan
    // family and exercise this switch, so a new record cannot silently disappear from EXPLAIN.
    private static string WindowFrameDetail(SqlWindowFunction function)
    {
        if (function.Frame is not { } frame) { return "RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW (default)"; }
        return frame.Syntax.Mode.ToString().ToUpperInvariant() + " BETWEEN " + Bound(frame.Syntax.Start) + " AND " + Bound(frame.Syntax.End) + (frame.Syntax.Exclusion switch
        {
            SqlWindowExclusion.CurrentRow => " EXCLUDE CURRENT ROW", SqlWindowExclusion.Group => " EXCLUDE GROUP",
            SqlWindowExclusion.Ties => " EXCLUDE TIES", _ => "",
        }) + (function.Expression.NullTreatment == SqlWindowNullTreatment.Default ? "" : " " + function.Expression.NullTreatment.ToString().ToUpperInvariant() + " NULLS");
        static string Bound(SqlWindowFrameBound bound) => bound.Kind switch
        {
            SqlWindowFrameBoundKind.UnboundedPreceding => "UNBOUNDED PRECEDING",
            SqlWindowFrameBoundKind.UnboundedFollowing => "UNBOUNDED FOLLOWING",
            SqlWindowFrameBoundKind.CurrentRow => "CURRENT ROW",
            _ => SqlExpressionRenderer.Render(bound.Offset!) + (bound.Kind == SqlWindowFrameBoundKind.Preceding ? " PRECEDING" : " FOLLOWING"),
        };
    }

    internal static string DescribeOperator(SqlPlan plan) => plan switch
    {
        SqlLockRowsPlan => "LockRows",
        SqlDistinctOnPlan => "DistinctOn",
        SqlRowScanPlan source => source.Name is null ? "ValuesScan" : "FunctionScan",
        SqlWindowAggregatePlan => "Window",
        SqlSequenceScopePlan => "Sequences",
        SqlSelectPlan => "Select",
        SqlSetOperationPlan p => p.Operator.ToString(),
        SqlRecursiveUnionPlan => "RecursiveUnion",
        SqlJoinPlan { Steps.Count: 0 } => "Select",
        SqlJoinPlan { Steps: { } steps } when steps.Exists(step => step.Hash is not null) => "HashJoin",
        SqlJoinPlan => "NestedLoopJoin",
        SqlSystemViewPlan => "SystemView",
        SqlGroupPlan => "Group",
        SqlSubqueryPlan => "Subqueries",
        SqlWithPlan => "With",
        SqlConstantPlan => "Constant",
        SqlCorrelatedSubqueryPlan => "CorrelatedSubqueries",
        SqlInsertSelectPlan => "InsertSelect",
        SqlInsertPlan => "Insert",
        SqlMergePlan => "Merge",
        SqlUpdatePlan => "Update",
        SqlDeletePlan => "Delete",
        SqlCreateTablePlan => "CreateTable",
        SqlCreateTableAsPlan => "CreateTableAs",
        SqlCreateSchemaPlan => "CreateSchema",
        SqlUserPlan user => user.Operator,
        SqlSequencePlan { Expression: SqlCreateSequenceExpression } => "CreateSequence",
        SqlSequencePlan { Expression: SqlAlterSequenceExpression } => "AlterSequence",
        SqlSequencePlan => "DropSequence",
        SqlCreateViewPlan => "CreateView",
        SqlDropViewPlan => "DropView",
        SqlDropTablePlan => "DropTable",
        SqlTruncatePlan => "Truncate",
        SqlDropSchemaPlan => "DropSchema",
        SqlAddColumnPlan => "AddColumn",
        SqlRenamePlan => "Rename",
        SqlAlterColumnPlan => "AlterColumn",
        SqlAlterIdentityPlan => "AlterIdentity",
        SqlDropColumnPlan => "DropColumn",
        SqlAddConstraintPlan => "AddConstraint",
        SqlDropConstraintPlan => "DropConstraint",
        SqlCreateIndexPlan => "CreateIndex",
        SqlDropIndexPlan => "DropIndex",
        SqlDefinitionPlan => "Definition",
        _ => throw new UnreachableException(),
    };

    private static string SequencePlanTarget(SqlQueryExpression expression)
        => expression switch
        {
            SqlCreateSequenceExpression p => (p.Sequence.SchemaName ?? DefaultSchema) + "." + p.Sequence.TableName,
            SqlAlterSequenceExpression p => (p.Sequence.SchemaName ?? DefaultSchema) + "." + p.Sequence.TableName,
            SqlDropSequenceExpression p => string.Join(", ", p.Sequences.Select(s => (s.SchemaName ?? DefaultSchema) + "." + s.TableName)),
            _ => "",
        };

    internal static DatabasePlanDescription Describe(SqlPlan plan, IEnumerable<Diagnostic>? diagnostics = null,
        SqlStatementMetrics? metrics = null, bool allowHashSpill = false, SqlCatalog? catalog = null, SqlPlanExecutor? executor = null)
    {
        var nodes = new List<DatabasePlanNode>();
        var spillPlan = plan;
        while (spillPlan is SqlWithPlan or SqlSubqueryPlan or SqlSequenceScopePlan)
        { spillPlan = spillPlan is SqlWithPlan with ? with.Input : spillPlan is SqlSequenceScopePlan sequence ? sequence.Input : ((SqlSubqueryPlan)spillPlan).Input; }
        bool recursiveDemand = plan.ContainsRecursion || plan is SqlSequenceScopePlan { Input.ContainsRecursion: true };
        Visit(plan, null);
        return DatabasePlanDescription.Create(nodes, diagnostics);

        long WrittenOrderRuns(SqlJoinPlan join) => join is SqlSearchedJoinPlan { Fallback: not null } ? metrics?.Analysis(join)?.WrittenOrderRuns ?? 0 : 0;

        string HashPolicy(SqlJoinPlan join, SqlJoinStep step)
        {
            if (step.Hash is null) { return "; hash_budget=no_spill"; }
            bool spilled = metrics?.SpilledHash(step) == true;
            bool eligible = metrics is not null ? metrics.AllowsHashSpill(step)
                : allowHashSpill && !recursiveDemand && !join.IsDistinct
                && join.Bindings.TrueForAll(binding => binding.Source.Derived is not { IsCorrelated: true })
                && join.Steps.TrueForAll(candidate => candidate.Hash is not null);
            // An order that was given up finished neither the hash that did not fit nor the ones behind it.
            bool isUnused = metrics is not null && (metrics.ComparedInsteadOfHash(step) || WrittenOrderRuns(join) > 0 && !metrics.BuiltHash(step));
            return "; hash_budget=" + (eligible || spilled ? metrics is null ? "spill_on_refusal_if_eligible" : "spill_on_refusal" : "no_spill")
                + (metrics is null ? "" : "; hash_status=" + (isUnused ? "not_used" : spilled ? "spilled" : "fitting"));
        }

        void QueryInput(SqlPlan input, SqlDeferredAccess? access, int parent)
        {
            if (access is not null)
            {
                if (access.Chosen is { } chosen) { Visit(chosen, parent); return; }
                int child = nodes.Count;
                Add("DeferredAccess", parent, detail: access.Term + "; chosen=when_lists_are_read");
                parent = child;
            }
            Visit(input, parent);
        }

        static string DistinctDetail(bool distinct, SqlReadStrategy? strategy)
            => !distinct ? "" : strategy?.Slots is null ? "; distinct_method=hash" : "; distinct_method=ordered";

        SqlReadStrategy? JoinStrategy(SqlJoinPlan join)
            => WrittenOrderRuns(join) > 0 ? null : SqlPlanExecutor.DriverStrategy(join);

        string GroupDetail(SqlGroupPlan group)
        {
            // An ordinary scalar aggregate has one state even on empty input.
            if (!SqlPlanExecutor.UsesGrouping(group)) { return ""; }
            var strategy = group.Input switch
            {
                SqlSelectPlan scan => SqlPlanExecutor.Strategy(scan.Access),
                SqlJoinPlan join => JoinStrategy(join),
                _ => null,
            };
            string detail = strategy is null ? "; group_method=hash" : "; group_method=ordered";
            if (strategy?.Adjacent is { } calls)
            { detail += "; ordered_distinct_aggregates=" + calls.Count(match => match); }
            return detail;
        }

        void Visit(SqlPlan current, int? parent, SqlSubqueryBinding? subqueryBinding = null)
        {
            System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
            int id = nodes.Count;
            string? target = current switch
            {
                SqlSelectPlan p => Target(p.Table),
                SqlSystemViewPlan p => p.View.Schema + "." + p.View.Name,
                SqlInsertPlan p => Target(p.Table),
                SqlMergePlan p => Target(p.Table),
                SqlInsertSelectPlan p => Target(p.Table),
                SqlUpdatePlan p => Target(p.Table),
                SqlDeletePlan p => Target(p.Table),
                SqlCreateTablePlan p => p.Schema + "." + p.Name,
                SqlCreateTableAsPlan p => p.Schema + "." + p.Name,
                SqlCreateSchemaPlan p => p.Name,
                SqlUserPlan p => p.Name,
                SqlSequencePlan p => SequencePlanTarget(p.Expression),
                SqlDropTablePlan p => p.Schema + "." + p.Name,
                SqlDropSchemaPlan p => p.Name,
                SqlAlterIdentityPlan p => p.Table.Schema + "." + p.Table.Name,
                SqlAddColumnPlan p => p.Schema + "." + p.Name,
                SqlDropColumnPlan p => p.Schema + "." + p.Name,
                SqlRenamePlan p => Target(p.Table),
                SqlAlterColumnPlan p => Target(p.Table),
                SqlAddConstraintPlan p => Target(p.Table),
                SqlDropConstraintPlan p => Target(p.Table),
                SqlCreateIndexPlan p => Target(p.Table),
                SqlDropIndexPlan p => Target(p.Table),
                SqlDefinitionPlan { Expression: SqlCreateFunctionExpression p } => p.Name,
                SqlDefinitionPlan { Expression: SqlDropFunctionExpression p } => p.Name,
                SqlDefinitionPlan { Expression: SqlCreateEnumExpression p } => p.Name,
                SqlDefinitionPlan { Expression: SqlAlterEnumExpression p } => p.Name,
                SqlDefinitionPlan { Expression: SqlDropTypeExpression p } => string.Join(", ", p.Names),
                SqlDefinitionPlan { Expression: SqlCreateDomainExpression p } => p.Name,
                SqlDefinitionPlan { Expression: SqlDropDomainExpression p } => p.Name,
                _ => null,
            };
            string? detail = current switch
            {
                SqlLockRowsPlan p => p.Detail,
                SqlDistinctOnPlan p => $"keys={p.KeySlots.Count}; limit={p.Limit}; offset={p.Offset}"
                    + (metrics is null ? "" : $"; rows_in={metrics.ActualCandidates(p) ?? 0}; groups_out={metrics.Analysis(p)?.DistinctOnGroups ?? 0}"),
                SqlWindowAggregatePlan p => QueryDetail(false, p.OrderBy, p.IsDistinct, p.Limit, p.Offset),
                SqlJoinPlan { Steps.Count: 0 } p => QueryDetail(p.Where is not null, p.OrderBy, p.IsDistinct, p.Limit, p.Offset) +
                    DistinctDetail(p.IsDistinct, null),
                SqlConstantPlan p => QueryDetail(p.Where is not null, p.OrderBy, p.IsDistinct, p.Limit, p.Offset) +
                    DistinctDetail(p.IsDistinct, null),
                SqlSetOperationPlan p => QueryDetail(false, p.OrderBy, !p.IsAll, p.Limit, p.Offset),
                SqlRecursiveUnionPlan p => (p.IsAll ? "UNION ALL" : "UNION DISTINCT") + "; demand_driven=true; working=previous_iteration" +
                    (metrics is null ? "" : "; iterations=" + (metrics.Analysis(p)?.RecursiveIterations ?? 0) +
                        "; rows=" + (metrics.Analysis(p)?.RecursiveRows ?? 0) + "; candidates=" + (metrics.ActualCandidates(p) ?? 0)),
                SqlSelectPlan p => QueryDetail(p.Where is not null, p.OrderBy, p.IsDistinct, p.Limit, p.Offset) +
                    DistinctDetail(p.IsDistinct, SqlPlanExecutor.Strategy(p.Access)) +
                    (p.OrderBy.Count > 0 && p.Access is (SqlOrderedIndexPath or SqlCoveredIndexPath { Seek: SqlOrderedIndexPath }) &&
                        SqlPlanExecutor.Strategy(p.Access) is not { SortRemoved: false } || Nearest(p) is not null ? "; sort_removed=true; order_source=index" : ""),
                SqlSystemViewPlan p => QueryDetail(p.Where is not null, p.OrderBy, p.IsDistinct, p.Limit, p.Offset) +
                    DistinctDetail(p.IsDistinct, null),
                SqlJoinPlan p => string.Join("; ", p.Steps.Select(step => $"{step.Kind}: {(step is SqlLateralLoopStep ? "LateralLoop" : recursiveDemand ? "demand-driven inputs" : step.Hash is not null ? metrics?.SpilledHash(step) == true ? "bounded hash" : "bounded in-memory hash" : step.Access is null ? "buffered inputs" : "correlated equality-prefix seek")}")) + "; " +
                    QueryDetail(p.Where is not null, p.OrderBy, p.IsDistinct, p.Limit, p.Offset) + JoinSearchDetail(p) +
                    DistinctDetail(p.IsDistinct, JoinStrategy(p)),
                SqlGroupPlan p => $"keys={p.Keys.Count}; aggregates={p.Aggregates.Count}; having={p.Having is not null}; " +
                    (p is not SqlGroupingSetsPlan extended ? "" : GroupingSetsDetail(extended)) +
                    (p.Aggregates.Exists(aggregate => aggregate.Filter is not null) ? $"filtered_aggregates={p.Aggregates.Count(aggregate => aggregate.Filter is not null)}; " : "") +
                    QueryDetail(false, p.OrderBy, p.IsDistinct, p.Limit, p.Offset) + GroupDetail(p) +
                    DistinctDetail(p.IsDistinct, null),
                SqlInsertPlan p => DmlDetail($"values rows={p.Rows.Count}", p.Returning),
                SqlInsertSelectPlan p => DmlDetail(null, p.Returning),
                SqlMergePlan p => DmlDetail($"join={p.JoinKind}; actions=written_order", p.Returning),
                SqlUpdatePlan p => DmlDetail($"assignments={p.Assignments.Count}; filter={p.Where is not null}", p.Returning),
                SqlDeletePlan p => DmlDetail($"filter={p.Where is not null}", p.Returning),
                SqlDefinitionPlan p => p.Expression.CommandType.ToString(),
                SqlSequencePlan p => p.Expression switch
                {
                    SqlCreateSequenceExpression create => SqlExpressionRenderer.Render(create),
                    SqlAlterSequenceExpression alter => SqlExpressionRenderer.Render(alter),
                    SqlDropSequenceExpression drop => SqlExpressionRenderer.Render(drop),
                    _ => null,
                },
                _ => null,
            };
            if (subqueryBinding is { IsRowCount: true })
            {
                detail = (string.IsNullOrEmpty(detail) ? "" : detail + "; ") +
                    "count=" + subqueryBinding.CountPosition.ToString().ToUpperInvariant();
            }
            if (metrics is not null && (subqueryBinding is not null || current is SqlRecursiveUnionPlan))
            {
                string spillDetail = SqlIndexedSpillMetrics.Detail(metrics, (object?)subqueryBinding ?? current);
                if (spillDetail.Length > 0) { detail = string.IsNullOrEmpty(detail) ? spillDetail : detail + "; " + spillDetail; }
            }
            if (current.ContainsSequences) { detail = (detail is null ? "" : detail + "; ") + "sequences=volatile; object_locks=transaction"; }
            bool describeRootSpill = ReferenceEquals(current, spillPlan) &&
                (current is not SqlWindowAggregatePlan windowOutput || metrics is null || !SqlWindowSpillMetrics.HasMaterializedOutput(metrics, windowOutput));
            if (describeRootSpill && metrics is not null && SqlSortSpillMetrics.For(metrics) is { } spill)
            {
                detail = (string.IsNullOrEmpty(detail) ? "" : detail + "; ") + $"spilled_bytes={spill.PhysicalBytes}; spill_peak_bytes={spill.PeakBytes}; spill_runs={spill.Runs}; spill_merge_passes={spill.MergePasses}";
            }
            if (describeRootSpill && metrics is not null && SqlHashSpillMetrics.For(metrics) is { HasOperatorSpill: true } hashSpill)
            {
                string prefix = SqlSortSpillMetrics.For(metrics) is null ? "" : "hash_";
                detail = (string.IsNullOrEmpty(detail) ? "" : detail + "; ") + $"{prefix}spilled_bytes={hashSpill.PhysicalBytes}; {prefix}spill_peak_bytes={hashSpill.PeakBytes}; {prefix}spill_runs={hashSpill.Runs}; {prefix}spill_merge_passes={hashSpill.MergePasses}";
                if (hashSpill.Batches != 0) { detail += $"; hash_spill_batches={hashSpill.Batches}; hash_spill_passes={hashSpill.Passes}"; }
                if (hashSpill.JoinSpilled) { detail += $"; hash_join_probe_chunk_reads={hashSpill.ProbeChunkReads}"; }
            }
            string? indexName = current switch
            {
                SqlCreateIndexPlan p => p.IndexName,
                SqlDropIndexPlan p => p.IndexName,
                _ => null,
            };
            Add(recursiveDemand && current is SqlJoinPlan { Steps.Count: > 0 } ? "NestedLoopJoin" : DescribeOperator(current),
                parent, target, indexName, detail, actual: metrics?.ActualCandidates(current));
            var conflict = current switch { SqlInsertPlan p => p.OnConflict, SqlInsertSelectPlan p => p.OnConflict, _ => null };
            if (conflict is SqlPartialOnConflictPlan partialConflict)
            {
                foreach (var proof in partialConflict.Proofs)
                { Add("ConflictArbiter", id, target, proof.Index.Name, "partial_predicate=" + proof.Index.Predicate + "; implied_by=" + proof.Proof); }
            }
            switch (current)
            {
                case SqlLockRowsPlan locking:
                    Visit(locking.Input, id);
                    break;
                case SqlDistinctOnPlan distinct:
                    Visit(distinct.Input, id);
                    break;
                case SqlWindowAggregatePlan window:
                    int windowParent = id;
                    // Parents describe later stages; the first execution group is nearest its input.
                    for (int groupIndex = window.Groups.Count - 1; groupIndex >= 0; groupIndex--)
                    {
                        var group = window.Groups[groupIndex];
                        int groupId = nodes.Count;
                        Add("WindowAgg", windowParent, null, null,
                            "partition=" + string.Join(", ", group.PartitionSyntax.Select(SqlExpressionRenderer.Render)) +
                            "; order=" + string.Join(", ", group.OrderSyntax.Select(key => SqlExpressionRenderer.Render(key.Expression) +
                                (key.IsDescending ? " DESC" : " ASC") + (NullsFirst(key) ? " NULLS FIRST" : " NULLS LAST"))) +
                            "; frames=" + string.Join(", ", group.Functions.Select(function => function.Name + ":" + WindowFrameDetail(function))) +
                            (metrics is null ? "" : "; frame_visits=" + group.Functions.Sum(function => metrics.ActualCandidates(function) ?? 0) +
                                "; transitions=" + group.Functions.Sum(function => metrics.Analysis(function)?.WindowTransitions ?? 0) +
                                "; inverse_transitions=" + group.Functions.Sum(function => metrics.Analysis(function)?.WindowInverseTransitions ?? 0) +
                                "; boundary_visits=" + group.Functions.Sum(function => metrics.Analysis(function)?.WindowBoundaryVisits ?? 0)) +
                            "; functions=" + string.Join(", ", group.Functions.Select(function => function.Name)) +
                            "; sort_shared=" + group.SortShared.ToString().ToLowerInvariant() +
                            (metrics?.ActualCandidates(group.Functions) is { } sorts ? "; sort_count=" + sorts : "") +
                            SqlWindowSpillMetrics.Detail(metrics, group), actual: metrics?.ActualCandidates(group));
                        windowParent = groupId;
                    }
                    Visit(window.Input, windowParent);
                    break;
                case SqlSequenceScopePlan sequence:
                    Visit(sequence.Input, id);
                    break;
                case SqlSetOperationPlan set:
                    foreach (var operand in set.Operands) { Visit(operand.Query, id); }
                    break;
                case SqlRecursiveUnionPlan recursive:
                    Visit(recursive.Anchor.Query, id);
                    Visit(recursive.Recursive.Query, id);
                    break;
                case SqlSelectPlan select:
                    if (Nearest(select) is { } search)
                    {
                        Add("SpatialNearestScan", id, Target(select.Table), search.Index.Name,
                            $"SPATIAL ({search.Index.ColumnNames[0]}) <->; nearest={search.Count}; work_limit={search.WorkLimit}; recheck=WHERE" +
                            (metrics is null ? "" : $"; candidates={metrics.ActualCandidates(search) ?? 0}"), actual: metrics?.ActualCandidates(select));
                        break;
                    }
                    Access(select.Table, select.Access, id, actual: metrics?.ActualCandidates(select), where: select.Where, nearest: select as SqlNearestSelectPlan, source: select.Source);
                    break;
                case SqlJoinPlan join:
                    if (join.Tree is { } root)
                    {
                        var pending = new Stack<(SqlJoinTree Node, int Parent, bool AfterOuter)>();
                        pending.Push((root, id, false));
                        while (pending.TryPop(out var next))
                        {
                            if (next.Node.Step is not { } treeStep)
                            {
                                JoinInput(next.Node.Binding, next.Parent);
                                continue;
                            }
                            if (next.AfterOuter)
                            {
                                var treeSeek = treeStep.Access!;
                                string bounds = string.Join(" AND ", treeSeek.InnerColumns.Select((column, i) =>
                                    $"{column.Name} = {JoinProbeReference(join.Bindings, treeSeek.OuterOrdinals[i])}"));
                                Index("IndexSeek", next.Parent, join.Bindings[treeSeek.InnerBinding].Source, treeSeek.Index,
                                    bounds + PartialProof(treeSeek), actual: metrics?.ActualCandidates(treeStep));
                                continue;
                            }
                            int treeId = nodes.Count;
                            string algorithm = treeStep is SqlLateralLoopStep lateralStep ? "LateralLoop; outer_refs=" + string.Join(", ", lateralStep.OuterReferences)
                                : recursiveDemand ? treeStep.Kind == SqlJoinType.FullOuter ? "FullNestedLoop; unmatched=both" : treeStep.Access is not null ? "IndexNestedLoop" : "NestedLoop"
                                : treeStep.Kind == SqlJoinType.FullOuter ? "FullHashJoin; unmatched=both"
                                : treeStep.Hash is not null ? "HashJoin" : treeStep.Access is not null ? "IndexNestedLoop" : "NestedLoop";
                            string normalization = treeStep.Kind == SqlJoinType.RightOuter ? "; normalized RIGHT to LEFT; physical=LeftOuter" : string.Empty;
                            Add(treeStep is SqlLateralLoopStep ? "LateralLoop" : "JoinStep", next.Parent, Target(join.Bindings[treeStep.Binding].Source),
                                detail: $"{treeStep.Kind}; {algorithm}{normalization}{HashPolicy(join, treeStep)}",
                                actual: metrics?.ActualCandidates(treeStep));
                            if (treeStep.Access is not null)
                            {
                                // Emit the inner probe only after the complete physical outer subtree.
                                pending.Push((next.Node, treeId, true));
                            }
                            else { pending.Push((next.Node.Right!, treeId, false)); }
                            pending.Push((next.Node.Left!, treeId, false));
                        }
                        break;
                    }
                    JoinSteps(id);
                    if (WrittenOrderRuns(join) is > 0 and var runs && join is SqlSearchedJoinPlan { Fallback: { } written })
                    {
                        Add("WrittenOrder", id, null, detail: $"runs={runs}; reason=memory");
                        join = written;
                        JoinSteps(nodes.Count - 1);
                    }
                    break;

                    void JoinSteps(int above)
                    {
                        int first = join.FirstBinding;
                        JoinInput(first, above);
                        SqlCatalogColumn[]? qualified = null;
                        Stack<(int Last, int Parent)>? blocks = null;
                        for (int i = 0; i < join.Steps.Count; i++)
                        {
                            var step = join.Steps[i];
                            int inner = join.InnerBinding(i);
                            var binding = join.Bindings[inner];
                            while (blocks is { Count: > 0 } && blocks.Peek().Last < i) { above = blocks.Pop().Parent; }
                            if (step is SqlBlockStep { Opens: { } block })
                            {
                                (blocks ??= new()).Push((i + block.Width - 1, above));
                                if (qualified is null)
                                {
                                    qualified = join.Columns.CopyToArray();
                                    foreach (var member in join.Bindings)
                                    {
                                        for (int n = 0; n < member.Source.Columns.Count; n++)
                                        {
                                            int slot = member.Offset + n;
                                            qualified[slot] = new(JoinProbeReference(join.Bindings, slot), qualified[slot].Type);
                                        }
                                    }
                                }
                                Add("JoinBlock", above, null, detail: "LeftOuter; ON " +
                                    SqlPredicateImplication.Describe([block.On], qualified));
                                above = nodes.Count - 1;
                            }
                            int stepId = nodes.Count;
                            string algorithm = !recursiveDemand && step.Hash is not null ? "HashJoin"
                                : step.Access is not null ? "IndexNestedLoop" : "NestedLoop";
                            long? estimated = null;
                            if (ReferenceEquals(step, join.Steps[0]) && join.InputEstimates is { } counts &&
                                counts[first] is { } outerCount && counts[inner] is { } innerCount)
                            {
                                estimated = step.Hash is not null ? Math.Min(outerCount.Count, innerCount.Count)
                                    : outerCount.Count * innerCount.Count;
                            }
                            var kind = step is SqlBlockStep ? SqlJoinType.Inner : step.Kind;
                            string normalization = kind == SqlJoinType.LeftOuter && binding.Offset < join.Bindings[first].Offset
                                ? "; normalized RIGHT to LEFT; physical=LeftOuter" : "";
                            Add("JoinStep", above, Target(binding.Source),
                                detail: $"{kind}; {algorithm}{normalization}; estimate_kind=heuristic{HashPolicy(join, step)}" +
                                    KeptJoinDetail(metrics?.Spill?.Kept, step),
                                estimated: estimated, actual: metrics?.ActualCandidates(step));
                            if (step.Access is { } seek)
                            {
                                Index("IndexSeek", stepId, binding.Source, seek.Index, JoinBounds(seek) + PartialProof(seek),
                                    actual: metrics?.ActualCandidates(binding));
                            }
                            else { JoinInput(inner, stepId); }
                        }
                    }

                    void JoinInput(int binding, int parentId)
                    {
                        var source = join.Bindings[binding].Source;
                        if (source.Table is { } table && join.Inputs.Count > 0)
                        {
                            Access(table, join.Inputs[binding].Access, parentId, join.InputEstimates?[binding],
                                metrics?.ActualCandidates(join.Bindings[binding]), join.Where, join.Bindings[binding].Offset,
                                source: source, restarted: WrittenOrderRuns(join) > 0 ||
                                    join.Inputs[binding].Access is SqlOrderedIndexPath { Strategy: null });
                        }
                        else { RelationScan(join.Bindings[binding], parentId); }
                    }

                    string JoinBounds(SqlJoinIndexPath seek) => string.Join(" AND ", seek.InnerColumns.Select((column, i) =>
                        $"{column.Name} = {JoinProbeReference(join.Bindings, seek.OuterOrdinals[i])}"));
                case SqlGroupPlan group:
                    Visit(group.Input, id);
                    break;
                case SqlCorrelatedSubqueryPlan correlated:
                    foreach (var child in correlated.Queries) { Visit(child.Query, id, child); }
                    QueryInput(correlated.Input, correlated.Deferred, id);
                    break;
                case SqlSubqueryPlan subqueries:
                    foreach (var child in subqueries.Queries) { Visit(child.Query, id, child); }
                    QueryInput(subqueries.Input, subqueries.Deferred, id);
                    break;
                case SqlWithPlan with:
                    foreach (var relation in with.Relations)
                    {
                        int materialization = nodes.Count;
                        Add(recursiveDemand ? "CteBuffer" : "Materialize", id, relation.Name);
                        using var analysis = metrics?.EnterRelationAnalysis(relation);
                        Visit(relation.Query, materialization);
                    }
                    Visit(with.Input, id);
                    break;
                case SqlInsertSelectPlan insert:
                    Visit(insert.Source, id);
                    break;
                case SqlMergePlan merge:
                    Visit(merge.Source.Associations, id);
                    for (int actionIndex = 0; actionIndex < merge.Actions.Count; actionIndex++)
                    {
                        var action = merge.Actions[actionIndex];
                        int actionId = nodes.Count;
                        Add("MergeAction", id, Target(merge.Table), detail: $"order={actionIndex + 1}; {action.MatchKind}; {action.Action}; condition={action.Condition is not null}; assignments={action.Assignments.Count}; insert_columns={action.InsertOrdinals.Count}");
                        foreach (var query in action.Queries) { Visit(query.Query, actionId, query); }
                    }
                    break;
                case SqlUpdatePlan update:
                    if (update.Source is { } updateSource) { Visit(updateSource.Associations, id); }
                    else { Access(update.Table, update.Access, id); }
                    break;
                case SqlDeletePlan delete:
                    if (delete.Source is { } deleteSource) { Visit(deleteSource.Associations, id); }
                    else { Access(delete.Table, delete.Access, id); }
                    break;
            }
        }

        static string? DmlDetail(string? detail, IReadOnlyList<SqlProjection>? returning)
            => returning is null ? detail :
                $"{(detail is null ? string.Empty : detail + "; ")}returning={returning.Count}; columns={string.Join(", ", returning.Select(column => column.Name))}";

        void RelationScan(SqlRelationBinding binding, int parent)
        {
            var source = binding.Source;
            if (source.Derived is { IsCommonTable: true } commonTable)
            {
                Add(commonTable.IsRecursiveReference ? "WorkTableScan" : "CteScan", parent, commonTable.Name);
                return;
            }
            if (source.Derived is { } derived)
            {
                int id = nodes.Count;
                string? detail = null;
                if (derived is SqlLateralRelation lateral)
                {
                    detail = "outer_refs=" + string.Join(", ", lateral.OuterReferences);
                    if (metrics is not null)
                    {
                        var work = metrics.Analysis(lateral);
                        detail += $"; executions={work?.LateralExecutions ?? 0}; rows={work?.Candidates ?? 0}";
                    }
                }
                if (derived.Query is SqlRowScanPlan scan)
                {
                    Add(DescribeOperator(scan), parent, scan.Name ?? "VALUES",
                        detail: Target(source) + (scan.Ordinality ? "; WITH ORDINALITY" : "") + (detail is null ? "" : "; " + detail),
                        estimated: scan.Estimate, actual: metrics?.ActualCandidates(derived is SqlLateralRelation ? derived : binding));
                    using var scope = metrics?.EnterRelationAnalysis(derived);
                    foreach (var query in scan.Queries) { Visit(query.Query, id); }
                    if (scan.Body is not null) { Visit(scan.Body.Query, id); }
                    return;
                }
                Add(derived.CatalogView is null ? "DerivedTable" : "View", parent, Target(source), detail: detail);
                using var analysis = metrics?.EnterRelationAnalysis(derived);
                Visit(derived.Query, id);
            }
            else if (source.Table is { } table) { Access(table, SqlScanPath.Instance, parent, source: source); }
            else { Add("SystemView", parent, Target(source)); }
        }

        // Null when the search was not chosen or gave up. The sort then reads through the ordinary path.
        SqlNearestPath? Nearest(SqlSelectPlan select)
            => select is SqlNearestSelectPlan { Path: { } path } && metrics?.Analysis(path) is not { SpatialFallbacks: > 0 } ? path : null;

        string NearestReason(SqlNearestSelectPlan plan)
            => "; NEAREST unused: " + (plan.Path is not { } path ? plan.Reason ?? "the statement sorts all rows"
                : $"the search gave up after {metrics!.ActualCandidates(path) ?? 0} candidates");

        void Index(string name, int parent, SqlRelationSource source, SqlCatalogIndex? index,
            string detail, long? estimated = null, long? actual = null, SqlCoveredIndexPath? leaf = null)
        {
            bool bounded = leaf is null ? index is not null : !leaf.Seek.Keys.IsAll;
            leaf ??= executor?.FindCoveredAccess(source, index is null ? null : new SqlIndexSeekPath(index, SqlKeySet.All), default);
            if (leaf is not null)
            {
                var work = metrics?.Analysis(source.Reads!);
                name = leaf.Seek.Index.IsClustered ? bounded ? "ClusteredIndexSeek" : "ClusteredIndexScan"
                    : leaf.FetchHeap || work?.BaseRowsFetched > 0 ? "IndexScanWithHeapFetch" : "IndexOnlyScan";
                if (metrics is not null)
                { detail += $"; index_entries_read={work?.IndexEntriesRead ?? 0}; base_rows_fetched={work?.BaseRowsFetched ?? 0}"; }
                index = leaf.Seek.Index;
            }
            Add(name, parent, Target(source), index?.Name, detail, estimated, actual);
        }

        void Access(SqlCatalogTable table, SqlAccessPath access, int parent, BTreeRangeCount? estimate = null,
            long? actual = null, SqlBoundExpression? where = null, int offset = 0, SqlNearestSelectPlan? nearest = null,
            SqlRelationSource source = default, bool restarted = false)
        {
            if (source.Table is null) { source = new(table); }
            var pages = SqlPlanExecutor.PricedPages(access);
            var leaf = access as SqlCoveredIndexPath;
            if (access is SqlIndexSeekPath || access.GetType() == typeof(SqlScanPath))
            { leaf = executor?.FindCoveredAccess(source, access as SqlIndexSeekPath, default); }
            if (leaf is not null) { access = leaf.Seek; }
            var trial = SqlPlanExecutor.Strategy(access) as SqlPlanExecutor.ReadTrial;
            // Join costing may still have the first count for this input.
            // Show the probe used by the final access decision.
            var comparison = access is SqlSpatialPath path ? path.Comparison :
                (access as SqlIndexSeekPath)?.Cost as SqlSpatialComparisonCost;
            estimate = comparison?.Estimate ?? estimate ?? (access switch
            {
                SqlIndexSeekPath seekPath => seekPath.Cost?.Estimate,
                SqlScanPath scanPath => scanPath.Cost?.Estimate,
                _ => null,
            });
            // A single covered interval shows its SQL bound and any spatial
            // decision. The count still supplies the estimated rows column.
            string? probe = estimate is { } count && (leaf is not { Seek.Keys.Count: 1 } || comparison is not null) ?
                $"estimate_kind={(count.IsComplete ? "exact_probe" : access is SqlIndexSeekPath { Keys.Count: > 16 } ? "sampled" : access is SqlIndexSeekPath ? "range" : "lower_bound")}; probe_entries={count.EntriesExamined}; probe_pages={count.PagesVisited}" : null;
            if ((pages ?? SqlPlanExecutor.PricedPages(access)) is { } misses)
            {
                string price = "pages=" + misses.ToString("0.##", CultureInfo.InvariantCulture);
                probe = probe is null ? price : probe + "; " + price;
            }
            if (trial is not null)
            {
                string initial = double.IsFinite(trial.OtherPerRow)
                    ? Math.Floor(trial.OtherPerRow / trial.Needed).ToString(System.Globalization.CultureInfo.InvariantCulture) : "unbounded";
                string attempt = "try_rows=" + initial;
                if (metrics?.Analysis(trial) is { } measured)
                {
                    attempt += measured.TrialStop == SqlReadStop.None ? "; try_abandoned=false" :
                        "; try_abandoned=true; reason=" + (measured.TrialStop == SqlReadStop.Rows ? "rows" : "memory");
                    attempt += "; try_read=" + measured.Candidates;
                }
                probe = probe is null ? attempt : probe + "; " + attempt;
            }
            if (access is SqlSpatialPath spatial)
            {
                string detail = $"SPATIAL ({spatial.Index.ColumnNames[0]}) {spatial.Predicate}; ranges={spatial.Ranges.Length}; recheck=WHERE";
                if (comparison is not null) { detail += $"; {probe}; {SpatialCounts(comparison)}"; }
                if (metrics is not null)
                {
                    detail += $"; overflow_candidates={metrics.ActualCandidates(spatial) ?? 0}";
                    if (metrics.Analysis(spatial) is { SpatialFallbacks: > 0 })
                    { detail += "; SPATIAL unused: candidate memory limit, using table scan"; }
                }
                if (nearest is not null) { detail += NearestReason(nearest); }
                Add("SpatialIndexScan", parent, Target(table), spatial.Index.Name, detail, actual: actual);
                return;
            }
            if (catalog?.GetPlanningIndexes(table.ObjectId).Exists(index => index.Spatial is not null) == true)
            {
                string reason = access switch
                {
                    SqlIndexSeekPath { IsUniqueEquality: true } when SqlPlanExecutor.MayUseSpatial(where, offset, table.Columns.Count)
                        => "unique seek",
                    SqlIndexSeekPath when comparison is not null => SpatialCounts(comparison),
                    SqlScanPath { SpatialReason: { } why } => why,
                    _ => "no eligible spatial filter on this scan",
                };
                probe = (probe is null ? "" : probe + "; ") + "SPATIAL unused: " + reason + (nearest is null ? "" : NearestReason(nearest));
            }
            if (access is SqlFullTextPath text)
            {
                Add(text.TopK ? "FullTextTopK" : "FullTextIndexScan", parent, Target(table), text.Index.Name,
                    $"FULLTEXT ({text.Index.ColumnNames[text.Column]}) config={text.Index.Analyzer!.Name}" + (probe is null ? "" : "; " + probe), actual: actual);
                return;
            }
            if (access is SqlOuterSeekPath outer)
            {
                var keys = new List<string>();
                for (int i = 0; i < outer.Keys.Count; i++) { keys.Add($"{outer.Index.ColumnNames[i]} = {OuterKey(outer.Keys[i])}"); }
                string alternative = !outer.IsUniqueKey && outer.Fallback is SqlIndexSeekPath constant ? "; alternative=" + constant.Index.Name : "";
                Index("IndexSeek", parent, source, outer.Index, string.Join(" AND ", keys) + alternative, estimated: outer.IsUniqueKey ? 1 : null, actual: actual);
                return;
            }
            if (access is SqlKeyedRowsPath keyed)
            {
                var index = (keyed as SqlKeyedIndexPath)?.Seek.Index;
                Index(index is null ? "KeyedTableScan" : "KeyedIndexSeek", parent, source, index,
                    detail: KeyedRowsDetail(keyed, table, metrics?.Spill?.Kept?.Find(keyed), metrics is not null) +
                    (probe is null ? "" : "; " + probe), actual: actual);
                return;
            }
            if (access is SqlEmptyPath)
            { Add("EmptyResult", parent, Target(table), detail: "WHERE is never TRUE", estimated: 0, actual: actual); return; }
            if (access is SqlScanPath) { Add("TableScan", parent, Target(table), detail: probe, estimated: estimate?.Count, actual: actual); return; }
            if (access is not SqlIndexSeekPath seek) { throw new UnreachableException(); }
            string? proof = seek switch { SqlPartialIndexSeekPath partial => partial.Proof, SqlOrderedIndexPath ordered => ordered.Proof, _ => null };
            string name = seek is SqlOrderedIndexPath ? "OrderedIndexScan" : "IndexSeek";
            string bounds = DescribeKeys(seek);
            if (seek is SqlOrderedIndexPath order)
            {
                bounds += (bounds.Length == 0 ? "" : "; ") + "direction=" + (order.Reverse ? "backward" : "forward");
                if (!restarted && order.Strategy is not { SortRemoved: false }) { bounds += "; sort_removed=true"; }
            }
            Index(name, parent, source, seek.Index,
                bounds +
                (proof is not null ? "; partial_predicate=" + seek.Index.Predicate + "; implied_by=" + proof : "") + (probe is null ? string.Empty : "; " + probe),
                estimated: estimate?.Count ?? (seek.Keys.AllUnique(seek.Index) ? seek.Keys.Count : null), actual: actual, leaf: leaf);
        }

        static string SpatialCounts(SqlSpatialComparisonCost comparison)
        {
            var tree = comparison.Estimate!.Value;
            string counts = $"btree_count{(tree.IsComplete ? "=" : ">=")}{tree.Count}; " +
                $"spatial_count{(comparison.StoppedEarly ? ">=" : "=")}{comparison.SpatialCount}";
            return comparison.FallbackEstimate is { } rows ? $"{counts}; btree_estimate={rows}" : counts;
        }

        void Add(string name, int? parent, string? target = null, string? index = null, string? detail = null, long? estimated = null, long? actual = null)
            => nodes.Add(new DatabasePlanNode { NodeId = nodes.Count, ParentId = parent, Operator = name, Target = target, Index = index, Detail = detail, EstimatedRows = estimated, ActualRows = actual });
    }

    private static string PartialProof(SqlJoinIndexPath path)
        => path is SqlPartialJoinIndexPath partial ? "; partial_predicate=" + path.Index.Predicate + "; implied_by=" + partial.Proof : "";

    private static string JoinProbeReference(IReadOnlyList<SqlRelationBinding> bindings, int ordinal)
    {
        var binding = bindings[InputOf(bindings, ordinal)];
        return (binding.Reference.Alias ?? binding.Source.Name) + "." + binding.Source.Columns[ordinal - binding.Offset].Name;
    }

    private static string Target(SqlRelationSource source) => source.Derived is not null ? source.Name : source.Schema + "." + source.Name;
    private static string Target(SqlCatalogTable table) => table.Schema + "." + table.Name;
    internal static string DescribeKeys(SqlIndexSeekPath seek)
    {
        var keys = seek.Keys;
        var names = seek.Index.ColumnNames;
        if (keys.IsAll) { return string.Empty; }
        if (keys.Point is { } point) { return string.Join(" AND ", point.Select(Equality)); }
        var ranges = keys.Ranges!;
        const int shown = 8;
        string suffix = ranges.Length > 1 ? (ranges.Length > shown ? ", ..." : "") + $"; ranges={ranges.Length}" : "";
        if (keys.EqualityCount > 0 && Array.TrueForAll(ranges, r => r.IsPoint && r.Start.Values!.Length == keys.EqualityCount &&
            !Array.Exists(r.Start.Values, static value => value is null)))
        {
            string columns = Tuple(names.Take(keys.EqualityCount));
            string values = string.Join(", ", ranges.Take(shown).Select(r => Tuple(r.Start.Values!.Select(Value))));
            return $"{columns} IN ({values})" + suffix;
        }
        return string.Join(" OR ", ranges.Take(shown).Select(DescribeRange)) + suffix;

        string Equality(object? value, int i) => value is null ? $"{names[i]} IS NULL" : $"{names[i]} = {Value(value)}";

        static string Tuple(IEnumerable<string> columns)
        {
            string text = string.Join(", ", columns);
            return columns.Skip(1).Any() ? "(" + text + ")" : text;
        }

        string DescribeRange(SqlKeyRange range)
        {
            if (range.IsPoint) { return string.Join(" AND ", range.Start.Values!.Select(Equality)); }
            var terms = new List<string>();
            var a = range.Start.Values;
            var b = range.End.Values;
            int fixedCount = 0;
            while (a is not null && b is not null && fixedCount < a.Length && fixedCount < b.Length &&
                !(range.Start.Like && fixedCount == a.Length - 1) && Equals(a[fixedCount], b[fixedCount]))
            {
                terms.Add(Equality(a[fixedCount], fixedCount));
                fixedCount++;
            }
            bool descending = fixedCount < names.Count && ((int)seek.Index.KeyOrders[fixedCount] & 2) != 0;
            Side(descending ? range.End : range.Start, true);
            Side(descending ? range.Start : range.End, false);
            if (terms.Count == 0 || terms.Count == fixedCount && !range.IsPoint && fixedCount < names.Count)
            { terms.Add(names[fixedCount] + " IS NOT NULL"); }
            return string.Join(" AND ", terms);

            void Side(SqlKeyBound bound, bool lower)
            {
                if (bound.Values is not { } values || values.Length <= fixedCount || values[^1] is null) { return; }
                if (bound.Like)
                {
                    string name = names[fixedCount];
                    string pattern = Value(values[^1] + "%");
                    if (range.Start.Like && range.End.Like)
                    {
                        if (!bound.After) { terms.Add(name + " LIKE " + pattern); }
                    }
                    else if (!lower) { terms.Add(name + " < " + Value(values[^1])); }
                    else { terms.Add(name + " >= " + Value(values[^1]) + " AND " + name + " NOT LIKE " + pattern); }
                    return;
                }
                string columns = Tuple(names.Skip(fixedCount).Take(values.Length - fixedCount));
                string op = lower ? ">" : "<";
                if (lower != (bound.After ^ descending)) { op += "="; }
                terms.Add(columns + " " + op + " " + Tuple(values.Skip(fixedCount).Select(Value)));
            }
        }
    }

    private static string Value(object? value) => value switch
    {
        null => "NULL",
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        SqlCharacter character => Value(character.Value),
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        ReadOnlyMemory<byte> bytes => "X'" + Convert.ToHexString(bytes.Span) + "'",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",
    };

    // A bound outer column no longer holds the alias of its relation.
    private static string OuterKey(SqlBoundExpression key) => key switch
    {
        SqlBoundOuterColumn outer => "outer." + outer.Reference.Column.Name,
        SqlBoundConstant { FoldedFrom: null } constant => Value(constant.Value),
        SqlBoundParameter parameter => Value(parameter.Value),
        _ => "(expression)",
    };

    private static string GroupingSetsDetail(SqlGroupingSetsPlan plan)
    {
        var sets = plan.GroupingSets ?? [Enumerable.Range(0, plan.Keys.Count).ToArray()];
        string membership = string.Join(",", sets.Select(set => "(" +
            string.Join(",", set.Select(key => key.ToString(CultureInfo.InvariantCulture))) + ")"));
        return FormattableString.Invariant($"grouping_sets={sets.Length}; set_keys=[{membership}]; subtotal_masks=postgresql; memory=statement_budget; spill=none; ");
    }

    private static string QueryDetail(bool filter, IReadOnlyList<SqlBoundOrdering> orderBy, bool distinct, SqlRowCount? limit, SqlRowCount? offset)
    {
        string ordering = string.Join(", ", orderBy.Select(key =>
            $"{(key.IsDescending ? "DESC" : "ASC")} NULLS {(key.NullsFirst ? "FIRST" : "LAST")}"));
        return FormattableString.Invariant($"filter={filter}; order_keys={orderBy.Count}; order_by=[{ordering}]; distinct={distinct}; limit={limit}; offset={offset}");
    }
}
