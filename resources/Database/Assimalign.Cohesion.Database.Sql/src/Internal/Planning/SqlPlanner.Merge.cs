using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private static bool IsMergeAction(SqlFunctionCallExpression call)
        => call.FunctionName.Equals("MERGE_ACTION", StringComparison.OrdinalIgnoreCase);

    private SqlPlan PlanMerge(SqlMergeExpression merge)
    {
        // Only writing actions require preservation (PostgreSQL prepjointree.c:232-246).
        bool byTarget = merge.Actions.Exists(action => action.MatchKind == SqlMergeMatchKind.NotMatchedByTarget && action.Action != SqlMergeAction.DoNothing);
        bool bySource = merge.Actions.Exists(action => action.MatchKind == SqlMergeMatchKind.NotMatchedBySource && action.Action != SqlMergeAction.DoNothing);
        // A LEFT step adds one binding. Preserve the whole source subtree when it
        // has several leaves, or when FULL must also emit unmatched build rows.
        bool sourceFirst = !bySource;
        var (table, evaluator, source, queries) = BindDmlSources(merge.Table, [merge.Source], merge.Condition, merge,
            merge: true, sourceFirst: sourceFirst, forceTree: bySource && (byTarget || merge.Source.Joins.Count != 0));
        var associations = source!.Associations;
        if (merge.Actions.Count == 0) { throw Invalid(); }
        var terminal = new HashSet<SqlMergeMatchKind>();
        var actions = new List<SqlMergeActionPlan>();
        foreach (var clause in merge.Actions)
        {
            if (clause.Action == SqlMergeAction.Insert) { RecordIdentityUsage(table); }
            if (clause.Action == SqlMergeAction.Delete) { RecordReferentialSequenceUsage(table); }
            if (clause.Action == SqlMergeAction.Update) { RecordReferentialSequenceUsage(table, deleting: false); }
            if (!Enum.IsDefined(clause.MatchKind) || !Enum.IsDefined(clause.Action) ||
                clause.MatchKind == SqlMergeMatchKind.NotMatchedByTarget && clause.Action is SqlMergeAction.Update or SqlMergeAction.Delete ||
                clause.MatchKind != SqlMergeMatchKind.NotMatchedByTarget && clause.Action == SqlMergeAction.Insert) { throw Invalid(); }
            if (terminal.Contains(clause.MatchKind))
            { throw new SqlPlanningException("CS05071", ErrorMessages.MergeWhenUnreachable, clause.Location); }
            if (clause.Condition is null) { terminal.Add(clause.MatchKind); }
            // PostgreSQL parse_merge.c:52-99: unmatched actions cannot name the absent side.
            var scope = clause.MatchKind switch
            {
                SqlMergeMatchKind.NotMatchedByTarget => evaluator.ForRelations(BindingRange(associations.Bindings, sourceFirst ? 0 : 1, associations.Bindings.Count - 1)),
                SqlMergeMatchKind.NotMatchedBySource => evaluator.ForRelations([source.Target]),
                _ => evaluator,
            };
            SqlBoundExpression? condition = null;
            var actionExpressions = new List<SqlExpression>(clause.Assignments.Count + (clause.Values?.Count ?? 0) +
                (clause.Condition is null ? 0 : 1));
            if (clause.Condition is { } predicate) { actionExpressions.Add(predicate); }
            for (int i = 0; i < clause.Assignments.Count; i++) { actionExpressions.Add(clause.Assignments[i].Value); }
            if (clause.Values is not null) { actionExpressions.AddRange(clause.Values); }
            var actionQueries = BindActionQueries(actionExpressions, merge.Table, scope);
            if (clause.Condition is { } filter)
            {
                // Keep these with the clause: SQ-M2 must not materialize a later action's
                // subqueries before an earlier action has decided whether to handle the row.
                ValidateMergeValue(filter, scope, "MERGE WHEN");
                condition = scope.BindPredicate(filter);
            }
            var assignments = new List<(int Ordinal, SqlBoundExpression Value)>();
            var assigned = new HashSet<int>();
            foreach (var assignment in clause.Assignments)
            {
                int ordinal = TargetOrdinal(assignment.ColumnName, assignment.Value);
                ValidateGeneratedWrite(table.Columns[ordinal], assignment.Value);
                ValidateIdentity(ordinal, assignment.Value, update: true);
                assignments.Add((ordinal, BindValue(ordinal, assignment.Value, scope)));
            }
            var ordinals = new List<int>();
            if (clause.Action == SqlMergeAction.Insert)
            {
                int count = clause.Columns?.Count ?? table.Columns.Count;
                for (int i = 0; i < count; i++)
                {
                    string name = clause.Columns is null ? table.Columns[i].Name : clause.Columns[i];
                    ordinals.Add(TargetOrdinal(name, merge.Condition));
                }
                if (table.HasGeneratedColumns && clause.Columns is null && clause.Values is { } supplied && supplied.Count < ordinals.Count)
                {
                    ordinals.RemoveRange(supplied.Count, ordinals.Count - supplied.Count);
                }
                if (!clause.IsDefaultValues && (clause.Values is null || clause.Values.Count != ordinals.Count))
                { throw new SqlPlanningException("CS05013", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.InsertRowWidth, clause.Values?.Count ?? 0, ordinals.Count), merge.Location); }
            }
            var values = new List<SqlBoundExpression>();
            if (!clause.IsDefaultValues && clause.Values is { } insertValues)
            {
                for (int i = 0; i < insertValues.Count; i++)
                {
                    ValidateGeneratedWrite(table.Columns[ordinals[i]], insertValues[i]);
                    if (clause.Overriding == SqlIdentityOverride.None) { ValidateIdentity(ordinals[i], insertValues[i], update: false); }
                    bool ignored = clause.Overriding == SqlIdentityOverride.User && table.Columns[ordinals[i]].Identity is not null && insertValues[i] is not SqlDefaultExpression;
                    var value = BindValue(ordinals[i], insertValues[i], scope, ignored);
                    if (ignored)
                    {
                        ValidateIgnoredIdentityInput(table.Columns[ordinals[i]], scope.StaticTypeOf(insertValues[i]), value, insertValues[i]);
                        value = SqlBoundDefaultItem.Instance;
                    }
                    values.Add(value);
                }
            }
            actions.Add(new(clause.MatchKind, clause.Action, condition, assignments, ordinals, values, clause.IsDefaultValues, actionQueries));

            int TargetOrdinal(string name, SqlExpression expression)
            {
                int ordinal = FindColumnOrdinal(table, name);
                if (!assigned.Add(ordinal))
                { throw new SqlPlanningException("CS01019", string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateAssignment, name), expression.Location); }
                return ordinal;
            }
        }
        ValidateMergeValue(merge.Condition, evaluator, "MERGE ON");
        var on = evaluator.BindPredicate(merge.Condition);
        var kind = bySource && byTarget ? SqlJoinType.FullOuter
            : bySource || byTarget ? SqlJoinType.LeftOuter : SqlJoinType.Inner;
        var root = associations.Tree;
        var boundary = root?.Step ?? (sourceFirst ? associations.Steps[^1] : associations.Steps[0]);
        var access = root?.Right?.Step is null && kind != SqlJoinType.FullOuter
            ? SelectJoinAccessPath(associations.Bindings, associations.Columns, ColumnEqualities(on),
                boundary.Binding, maySwap: associations.Bindings.Count == 2 && kind == SqlJoinType.Inner)
            : null;
        var step = boundary with { Kind = kind, Condition = on, Access = access };
        if (kind == SqlJoinType.FullOuter)
        {
            // Match #1525's FULL JOIN eligibility, including the complete ON safety proof.
            // PostgreSQL prepjointree.c:238-240 chooses FULL; joinrels.c:1165-1179
            // refuses it when neither a merge nor a hash path is available.
            var keys = HashKeys(on, associations.Bindings, associations.Columns, 1, associations.Bindings.Count - 1, fullFrame: true);
            if (keys is null)
            {
                throw new SqlPlanningException("CS05070", ErrorMessages.FullJoinCondition, merge.Condition.Location);
            }
            step = step with { Hash = keys };
        }
        var columns = new List<SqlCatalogColumn>(associations.Columns);
        var bindings = associations.Bindings.CopyToArray();
        for (int i = 0; i < bindings.Length; i++)
        {
            var binding = bindings[i];
            if (!(binding.IsTarget ? byTarget : bySource)) { continue; }
            for (int j = binding.Offset; j < binding.Offset + binding.FrameWidth; j++)
            { columns[j] = NullableColumn(columns[j]); }
            if (binding.UsingColumns is { Count: > 0 } merged)
            { bindings[i] = binding with { UsingColumns = NullableMerged(merged) }; }
        }
        if (bySource)
        {
            // One bit of evidence for the entire right subtree, even an all-NULL row.
            bindings[^1] = bindings[^1] with { TracksPresence = true };
            columns.Add(_hiddenBigInt);
        }
        associations = associations with
        {
            Bindings = bindings,
            Columns = columns,
            Projections = associations.Projections.MapToArray((projection, i) =>
                projection with { IsNullable = columns[i < source.Target.HiddenOrdinal ? i : i + SqlRecordLocation.FrameCells].IsNullable }),
            Steps = associations.Steps.MapToArray(existing => ReferenceEquals(existing, boundary) ? step : existing),
            Tree = root is null ? null : root with { Step = step },
        };
        var input = source with { Associations = PushJoinPredicates(associations) };
        return WrapSubqueries(new SqlMergePlan(table, input, actions, on, BindMergeReturning(merge, input), columns.Count)
        { JoinKind = sourceFirst && byTarget ? SqlJoinType.RightOuter : kind }, queries);

        void ValidateIdentity(int ordinal, SqlExpression expression, bool update)
        {
            if (table.Columns[ordinal].Identity is { IsAlways: true } && expression is not SqlDefaultExpression)
            { throw SqlPlanningException.IdentityViolation(table.Columns[ordinal].Name, update ? ErrorMessages.IdentityUpdateForbidden : ErrorMessages.IdentityInsertForbidden); }
        }

        SqlBoundExpression BindValue(int ordinal, SqlExpression expression, SqlExpressionEvaluator scope, bool ignored = false)
        {
            if (expression is SqlDefaultExpression)
            { RecordColumnSequenceUsage(table, table.Columns[ordinal]); return SqlBoundDefaultItem.Instance; }
            ValidateMergeValue(expression, scope);
            var type = scope.StaticTypeOf(expression);
            var target = table.Columns[ordinal];
            if (!CanAssignInsertType(type, target.Type.Type))
            { throw new SqlPlanningException("CS02003", string.Format(CultureInfo.CurrentCulture, ErrorMessages.MergeAssignmentType, type, target.Name, target.Type.Type), expression.Location); }
            return ignored ? scope.BindIgnoredIdentityInput(expression) : scope.Bind(expression);
        }

        SqlPlanningException Invalid() => new("CS05013", ErrorMessages.MergeActionInvalid, merge.Location);
    }

    private bool FoldQueryConstants => _queryScopes?.DeferQueryEvaluation != true;

    private static SqlCatalogColumn NullableColumn(SqlCatalogColumn column) => column.IsNullable ? column
        : new SqlCatalogColumn(column.Name, column.Type, true, column.DefaultLiteral,
            column.Collation, column.DomainName, column.DefaultFunctionCalls) { Generation = column.Generation, Spatial = column.Spatial };

    private static Dictionary<int, SqlUsingColumn> NullableMerged(Dictionary<int, SqlUsingColumn> merged)
    {
        var nullable = new Dictionary<int, SqlUsingColumn>(merged.Count);
        foreach (var (ordinal, column) in merged) { nullable.Add(ordinal, column with { Column = NullableColumn(column.Column) }); }
        return nullable;
    }

    private IReadOnlyList<SqlSubqueryBinding> BindActionQueries(IEnumerable<SqlExpression> expressions,
        SqlTableReference? target, SqlExpressionEvaluator evaluator, bool scalarValues = false, int? scopeId = null)
    {
        var state = _queryScopes ??= new();
        bool deferred = state.DeferQueryEvaluation;
        var scopeless = CachedScopelessEvaluator;
        state.DeferQueryEvaluation = true;
        CachedScopelessEvaluator = null;
        try
        {
            var nodes = WalkSubqueries(expressions);
            // MERGE has its own lazy action frame. SET and VALUES use the statement frame
            // and defer each scalar until execution reaches that expression.
            return BindSubqueries(scalarValues ? ScalarSubqueries(nodes) : nodes, dml: target,
                scope: new SqlCorrelationScope(scopeId ?? NextCorrelationScope(), evaluator, OuterScope),
                deferValues: scalarValues);
        }
        finally
        {
            state.DeferQueryEvaluation = deferred;
            CachedScopelessEvaluator = scopeless;
        }
    }

    private void ValidateMergeValue(SqlExpression expression, SqlExpressionEvaluator scope, string? predicate = null)
    {
        if (ContainsAggregate(expression)) { throw new SqlPlanningException("CS05017", ErrorMessages.MergeAggregate, expression.Location); }
        if (ContainsStar(expression)) { throw new SqlPlanningException("CS05013", ErrorMessages.MergeStar, expression.Location); }
        if (predicate is null) { ValidateExpression(expression, scope, _subqueryTypes); }
        else { ValidatePredicate(expression, scope, predicate, _subqueryTypes); }
    }

    private IReadOnlyList<SqlProjection>? BindMergeReturning(SqlMergeExpression merge, SqlDmlSource source)
    {
        if (merge.Returning is null) { return null; }
        var actionSlots = new Dictionary<SqlExpression, int>(ReferenceEqualityComparer.Instance);
        foreach (var column in merge.Returning)
        {
            if (ContainsAggregate(column.Expression))
            { throw new SqlPlanningException("CS05017", ErrorMessages.ReturningAggregate, column.Expression.Location); }
            Find(column.Expression);
        }
        var associations = source.Associations;
        // Every changed row has an old or new target for RETURNING, including INSERT.
        // Only the association frame before action selection can lack the target.
        var columns = associations.Columns.CopyToArray();
        var targetColumns = associations.Bindings[source.TargetBinding].Source.Columns;
        for (int i = 0; i < targetColumns.Count; i++) { columns[source.Target.Offset + i] = targetColumns[i]; }
        var scope = DmlEvaluator(columns, associations.Bindings, merge.Table, foldConstants: false)
            .ForOrdering([new SqlProjection("merge_action", null, null, DatabaseType.String)], actionSlots, associations.Columns.Count);
        return BindProjections(merge.Returning, columns, scope, source.VisibleOrdinals);

        void Find(SqlExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlFunctionCallExpression call && IsMergeAction(call)) { actionSlots.Add(call, 0); }
            foreach (var child in Children(expression)) { Find(child); }
        }
    }
}
