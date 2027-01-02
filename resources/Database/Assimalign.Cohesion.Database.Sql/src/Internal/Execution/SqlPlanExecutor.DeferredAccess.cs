using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private string? DeferredTerm(SqlPlan input, IReadOnlyList<SqlSubqueryBinding> queries)
    {
        if (!queries.Exists(static q => !q.IsCorrelated && !q.IsDeferred && !q.IsRowCount &&
            q.Kind is SqlSubqueryKind.Set or SqlSubqueryKind.Scalar)) { return null; }
        return Find(input, queries);

        string? Find(SqlPlan plan, IReadOnlyList<SqlSubqueryBinding> queries) => plan switch
        {
            SqlSelectPlan { Access: SqlEmptyPath or SqlIndexSeekPath { IsUniqueEquality: true } } => null,
            SqlSelectPlan p => TableTerm(p.Table, p.Where, queries),
            SqlUpdatePlan { Source: null, Access: SqlEmptyPath or SqlIndexSeekPath { IsUniqueEquality: true } } => null,
            SqlDeletePlan { Source: null, Access: SqlEmptyPath or SqlIndexSeekPath { IsUniqueEquality: true } } => null,
            SqlUpdatePlan p => p.Source is null ? TableTerm(p.Table, p.Where, queries) : Find(p.Source.Associations, queries),
            SqlDeletePlan p => p.Source is null ? TableTerm(p.Table, p.Where, queries) : Find(p.Source.Associations, queries),
            SqlMergePlan p => Find(p.Source.Associations, queries),
            SqlJoinPlan { Tree: null, IsEmpty: false } p => JoinTerm(p, queries),
            SqlGroupPlan p => Find(p.Input, queries),
            SqlWindowAggregatePlan p => Find(p.Input, queries),
            SqlLockRowsPlan p => Find(p.Input, queries),
            SqlDistinctOnPlan p => Find(p.Input, queries),
            _ => null,
        };

        static string? JoinTerm(SqlJoinPlan join, IReadOnlyList<SqlSubqueryBinding> queries)
        {
            if (Term(join.Where, join.Columns, queries) is { } where) { return where; }
            foreach (var step in join.Steps)
            { if (Term(step.Condition, join.Columns, queries) is { } on) { return on; } }
            return null;
        }

        string? TableTerm(SqlCatalogTable table, SqlBoundExpression? condition, IReadOnlyList<SqlSubqueryBinding> queries)
        {
            var indexes = _catalog.GetPlanningIndexes(table.ObjectId);
            if (indexes.Count == 0) { return null; }
            return Term(condition, table.Columns, queries, ordinal => indexes.Exists(index =>
                index.Posting is null && index.ColumnNames.Exists(name =>
                    string.Equals(table.Columns[ordinal].Name, name, StringComparison.OrdinalIgnoreCase))));
        }

        static string? Term(SqlBoundExpression? term, IReadOnlyList<SqlCatalogColumn> columns,
            IReadOnlyList<SqlSubqueryBinding> queries, Func<int, bool>? indexed = null)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (term)
            {
                case SqlBoundLogical logical:
                    foreach (var operand in logical.Operands)
                    { if (Term(operand, columns, queries, indexed) is { } found) { return found; } }
                    break;
                case SqlBoundUnary { Operator: SqlUnaryOperator.Not } unary:
                    return Term(unary.Operand, columns, queries, indexed);
                case SqlBoundBooleanTest test: return Term(test.Operand, columns, queries, indexed);
                case SqlBoundIsNull test: return Term(test.Operand, columns, queries, indexed);
                case SqlBoundInSubquery { Operand: SqlBoundColumn key } list when Ready(list.Slot, key.Ordinal):
                    return columns[key.Ordinal].Name + (list.IsNegated ? " NOT IN" : " IN") + " (SELECT ...)";
                case SqlBoundQuantifiedComparison { Operand: SqlBoundColumn key } quantified when Ready(quantified.Slot, key.Ordinal):
                    return columns[key.Ordinal].Name + " " + Op(quantified.Operator) + (quantified.All ? " ALL" : " ANY") + " (SELECT ...)";
                case SqlBoundBinary binary when SqlKeySetBuilder.IsComparison(binary.Operator):
                    if (binary.Left is SqlBoundColumn left && binary.Right is SqlBoundSubquery rightQuery && Ready(rightQuery.Slot, left.Ordinal))
                    { return columns[left.Ordinal].Name + " " + Op(binary.Operator) + " (SELECT ...)"; }
                    if (binary.Right is SqlBoundColumn right && binary.Left is SqlBoundSubquery leftQuery && Ready(leftQuery.Slot, right.Ordinal))
                    { return "(SELECT ...) " + Op(binary.Operator) + " " + columns[right.Ordinal].Name; }
                    break;
            }
            return null;

            bool Ready(int slot, int ordinal) => (indexed is null || indexed(ordinal)) &&
                queries.Exists(q => q.Slot == slot && !q.IsCorrelated && !q.IsDeferred && !q.IsRowCount);
        }

        static string Op(SqlBinaryOperator op) => op switch
        {
            SqlBinaryOperator.Equal => "=",
            SqlBinaryOperator.NotEqual => "<>",
            SqlBinaryOperator.LessThan => "<",
            SqlBinaryOperator.LessOrEqual => "<=",
            SqlBinaryOperator.GreaterThan => ">",
            _ => ">=",
        };
    }

    private static SqlDeferredAccess? DeferredAccess(SqlPlan plan) => plan switch
    {
        SqlSubqueryPlan p => p.Deferred,
        SqlCorrelatedSubqueryPlan p => p.Deferred,
        _ => null,
    };

    /// <summary>
    /// Chooses the access paths of a query level whose subqueries have run.
    /// </summary>
    private SqlPlan ChooseDeferred(SqlPlan input, SqlDeferredAccess? access, SqlSubqueryValues frame,
        SqlStatementContext statement, CancellationToken token)
    {
        if (access is null) { return input; }
        if (access.HoldsFor(frame.StatementValues)) { return access.Chosen!; }
        bool hasLongList = false;
        foreach (int slot in frame.Queries.Keys) { hasLongList |= frame.TryGet(slot, out var values) && values.Length > 16; }
        var planner = new SqlPlanner(_catalog, null, _definitions.Functions, token, statement);
        var evaluator = ExecutionEvaluator(frame, token);
        long budget = _definitions.StatementMemoryBudget;
        long bytes = 0;
        var bound = Bind(input);
        if (bytes != 0 && !TryReserveKeys()) { bound = input; }
        // The readers of a recursive query are counted for the bound order. The join of a write keeps all the rows that it reads.
        bool keepsOrder = access.IsRepeated || RecursiveState is not null && input is SqlRelationPlan;
        bool singlePass = false;
        foreach (var query in frame.Queries.Values) { singlePass |= ObservableChild(query); }
        return access.Keep(CostCore(bound, statement, token, relations: null, access.CanSpill,
            queryKeys: (keepsOrder ? QueryKeys.FixedOrder : QueryKeys.Unbound) |
                (singlePass ? QueryKeys.SinglePass : QueryKeys.Unbound)), frame.StatementValues);

        // Keys take at most a sixteenth of the memory. Without room for them the level reads as without its subqueries.
        bool TryReserveKeys()
        {
            if (bytes > budget / 16 || bytes > statement.Metrics.AvailableWithMembership(budget)) { return false; }
            if (frame.TryAdmitIndependent(bytes)) { return true; }
            // The frames of a recursion have no memory of their own. The run that owns the values gives the keys back.
            if (!frame.OwnsStatementValues) { return false; }
            access.Reserve(statement.Metrics, bytes, budget);
            return true;
        }

        SqlAccessPath Keys(SqlCatalogTable table, SqlAccessPath original, SqlBoundExpression? condition, int offset = 0, SqlRelationSource source = default)
        {
            if (condition is null || original is SqlEmptyPath or SqlFullTextPath or SqlOuterSeekPath { IsUniqueKey: true })
            { return original; }
            int limit = int.MaxValue;
            if (hasLongList &&
                FullRangeIndex(_catalog.GetPlanningIndexes(table.ObjectId)) is { } index &&
                TryResolveSeekTree(table, index, out var tree) && tree.EstimateRange(IndexKeyRange.All) is long size)
            {
                limit = (int)Math.Clamp(size * (SqlLinearJoinSearch.ScanCost + maximumListWork) /
                    (SqlLinearJoinSearch.SeekCost + (FindCoveredAccess(source, null, token) is null
                        ? SqlLinearJoinSearch.FetchCost : SqlLinearJoinSearch.ScanCost) + maximumListWork), 16, int.MaxValue);
            }
            var path = planner.SelectAccessPath(table, condition, offset, frame: frame, evaluator: evaluator,
                listLimit: limit, budget: budget);
            if (path is SqlEmptyPath) { return path; }
            if (path is not SqlIndexSeekPath seek) { return original; }
            if (seek.Cost?.Alternatives is { } choices)
            {
                for (int i = 0; i < choices.Count; i++)
                {
                    var keys = choices[i].Keys;
                    if (keys.Encoded is { } shared)
                    {
                        int previous = 0;
                        while (previous < i && !ReferenceEquals(choices[previous].Keys.Encoded, shared)) { previous++; }
                        if (previous != i) { continue; }
                    }
                    bytes += keys.Bytes;
                }
            }
            else { bytes += seek.Keys.Bytes; }
            if (original is SqlOuterSeekPath outer && !seek.IsUniqueEquality) { return outer with { Fallback = seek }; }
            if (original is SqlKeyedRowsPath keyed && !seek.IsUniqueEquality) { return keyed.WithSource(seek); }
            return seek;
        }

        SqlAccessPath SelectKeys(SqlSelectPlan scan)
        {
            var path = Keys(scan.Table, scan.Access, scan.Where, source: scan.Source);
            return scan.Access is SqlOrderedIndexPath && path is SqlIndexSeekPath { IsUniqueEquality: false } &&
                !ReferenceEquals(path, scan.Access)
                ? planner.OrderCandidates(scan.Table, path, scan.Projections, scan.OrderBy, scan.Where) : path;
        }

        SqlPlan Bind(SqlPlan plan) => plan switch
        {
            SqlSelectPlan p => p with { Access = SelectKeys(p) },
            SqlUpdatePlan { Source: null } p => p with { Access = Keys(p.Table, p.Access, p.Where) },
            SqlDeletePlan { Source: null } p => p with { Access = Keys(p.Table, p.Access, p.Where) },
            SqlUpdatePlan { Source: { } source } p => p with { Source = source with { Associations = Join(source.Associations) } },
            SqlDeletePlan { Source: { } source } p => p with { Source = source with { Associations = Join(source.Associations) } },
            SqlMergePlan p => p with { Source = p.Source with { Associations = Join(p.Source.Associations) } },
            SqlJoinPlan join => Join(join),
            SqlGroupPlan p => p with { Input = Bind(p.Input) },
            SqlWindowAggregatePlan p => p with { Input = Bind(p.Input) },
            SqlLockRowsPlan p => p with { Input = (SqlRelationPlan)Bind(p.Input) },
            SqlDistinctOnPlan p => p with { Input = (SqlRelationPlan)Bind(p.Input) },
            _ => plan,
        };

        SqlJoinPlan Join(SqlJoinPlan plan)
        {
            var inputs = plan.Inputs.CopyToArray();
            for (int i = 0; i < inputs.Length; i++)
            {
                var binding = plan.Bindings[i];
                if (binding.Source.Table is not { } table) { continue; }
                var condition = plan.AddingStep(i) is { Kind: SqlJoinType.LeftOuter } added
                    ? added.Condition : SqlPlanner.JoinCondition(plan, inputs[i].Filter);
                inputs[i] = inputs[i] with { Access = Keys(table, inputs[i].Access, condition, binding.Offset, binding.Source) };
            }
            if (planner.EmptyJoin(plan, inputs, frame, evaluator, budget) is { } empty) { return empty; }
            return SqlPlanner.WithoutEmptyProbes(plan with
            {
                Inputs = inputs, Groups = plan.Groups is { } groups ? groups.With(Join(groups.Plan)) : null,
            });
        }
    }
}
