using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // The first question concerns stored rows. A LEFT step can also supply a row
    // of NULLs, even for a NOT NULL key. Only conditions above that step can rule
    // this row out. Its own ON can rule out matches, never the preserved input.
    internal SqlJoinPlan? EmptyJoin(SqlJoinPlan plan, SqlJoinInput[] inputs,
        SqlSubqueryValues? frame = null, SqlExpressionEvaluator? evaluator = null, long? budget = null)
    {
        if (plan.Tree is not null || plan.Steps.Count == 0) { return null; }
        // A NULL scalar and an empty membership result also rule out matches
        // on a column which has no index of its own.
        if (frame is not null)
        {
            if (CannotMatch(plan.Where, frame)) { return Empty(plan, inputs); }
            foreach (var joined in plan.Steps)
            {
                if (!CannotMatch(joined.Condition, frame)) { continue; }
                if (joined.Kind != SqlJoinType.LeftOuter) { return Empty(plan, inputs); }
                inputs[joined.Binding] = inputs[joined.Binding] with { Access = SqlEmptyPath.Instance };
            }
        }
        for (int i = 0; i < inputs.Length; i++)
        {
            var binding = plan.Bindings[i];
            var step = i == 0 ? null : plan.Steps[i - 1];
            if (step?.Kind != SqlJoinType.LeftOuter)
            {
                if (inputs[i].Access is SqlEmptyPath) { return Empty(plan, inputs); }
                continue;
            }
            if (inputs[i].Access is not SqlEmptyPath && step.Condition is not
                (null or SqlBoundBinary { Left: SqlBoundColumn, Right: SqlBoundColumn }))
            {
                // A restriction on a preserved column in ON cannot be pushed into its
                // table. It can still establish that the added table has no partners.
                for (int left = 0; left < i; left++)
                {
                    var source = plan.Bindings[left];
                    if (source.Source.Table is not { } table ||
                        left != 0 && plan.Steps[left - 1].Kind == SqlJoinType.LeftOuter &&
                        !RejectsAddedRow(step.Condition, source)) { continue; }
                    if (SelectAccessPath(table, step.Condition, source.Offset, restrictions: [], frame: frame,
                        evaluator: evaluator, budget: budget) is not SqlEmptyPath) { continue; }
                    inputs[i] = inputs[i] with { Access = SqlEmptyPath.Instance };
                    break;
                }
            }
            if (!RequiresPartner(plan, i)) { continue; }
            if (inputs[i].Access is SqlEmptyPath || frame is null && binding.Source.Table is { } added &&
                SelectAccessPath(added, JoinCondition(plan, step.Condition), binding.Offset, restrictions: [],
                    frame: frame, evaluator: evaluator, budget: budget) is SqlEmptyPath)
            { return Empty(plan, inputs); }
        }
        return null;

        static SqlJoinPlan Empty(SqlJoinPlan plan, SqlJoinInput[] inputs)
        {
            for (int i = 0; i < inputs.Length; i++)
            { inputs[i] = inputs[i] with { Access = SqlEmptyPath.Instance }; }
            return WithoutEmptyProbes(plan with { Inputs = inputs });
        }
    }

    private static bool CannotMatch(SqlBoundExpression? term, SqlSubqueryValues frame)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (term)
        {
            case SqlBoundLogical logical:
                foreach (var child in logical.Operands)
                { if (CannotMatch(child, frame) != logical.IsOr) { return !logical.IsOr; } }
                return logical.IsOr;
            case SqlBoundBinary comparison when SqlKeySetBuilder.IsComparison(comparison.Operator):
                return Missing(comparison.Left, frame) || Missing(comparison.Right, frame);
            case SqlBoundInSubquery { IsNegated: false } list:
                return frame.TryGet(list.Slot, out var values) && values.Length == 0;
            case SqlBoundQuantifiedComparison { All: false } any:
                return frame.TryGet(any.Slot, out var items) && items.Length == 0;
            default: return false;
        }

        static bool Missing(SqlBoundExpression operand, SqlSubqueryValues frame)
            => operand is SqlBoundSubquery query && frame.TryGet(query.Slot, out var result) &&
                (result.Length == 0 || result[0] is null);
    }

    internal static bool RequiresPartner(SqlJoinPlan plan, int i)
    {
        var binding = plan.Bindings[i];
        if (RejectsAddedRow(plan.Where, binding)) { return true; }
        for (int j = i; j < plan.Steps.Count; j++)
        {
            if (plan.Steps[j].Kind == SqlJoinType.Inner && RejectsAddedRow(plan.Steps[j].Condition, binding))
            { return true; }
        }
        return false;
    }

    internal static SqlBoundExpression? JoinCondition(SqlJoinPlan plan, SqlBoundExpression? filter)
    {
        List<SqlBoundExpression>? terms = null;
        if (filter is not null) { (terms ??= []).Add(filter); }
        if (plan.Where is not null) { (terms ??= []).Add(plan.Where); }
        foreach (var step in plan.Steps)
        {
            if (step.Kind == SqlJoinType.Inner && step.Condition is { } condition &&
                condition is not SqlBoundBinary { Left: SqlBoundColumn, Right: SqlBoundColumn })
            { (terms ??= []).Add(condition); }
        }
        return terms is null ? null : Conjunction(terms);
    }

    private static bool RejectsAddedRow(SqlBoundExpression? expression, SqlRelationBinding binding)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is null) { return false; }
        if (expression is SqlBoundLogical logical)
        {
            foreach (var term in logical.Operands)
            { if (RejectsAddedRow(term, binding) != logical.IsOr) { return !logical.IsOr; } }
            return logical.IsOr;
        }
        if (expression is SqlBoundBooleanTest test)
        {
            if (test.TruthValue == SqlTruthValue.True && !test.IsNegated) { return RejectsAddedRow(test.Operand, binding); }
            return (test.TruthValue == SqlTruthValue.Unknown) == test.IsNegated && Unknown(test.Operand, binding);
        }
        if (expression is SqlBoundUnary { Operator: SqlUnaryOperator.Not } not) { return Unknown(not.Operand, binding); }
        int end = binding.Offset + binding.Source.Columns.Count;
        for (int column = binding.Offset; column < end; column++)
        {
            if (SqlPredicateImplication.RejectsNull(expression, column) ||
                expression is SqlBoundIn { Candidates.Length: > 0, Operand: SqlBoundColumn member } && member.Ordinal == column ||
                expression is SqlBoundLike { Operand: SqlBoundColumn text } && text.Ordinal == column ||
                expression is SqlBoundBetween { LowOperand: SqlBoundColumn low, HighOperand: SqlBoundColumn high } &&
                    low.Ordinal == column && high.Ordinal == column ||
                expression is SqlBoundInSubquery { IsNegated: false, Operand: SqlBoundColumn key } && key.Ordinal == column ||
                expression is SqlBoundQuantifiedComparison { All: false, Operand: SqlBoundColumn any } && any.Ordinal == column)
            { return true; }
        }
        return false;

        static bool Unknown(SqlBoundExpression term, SqlRelationBinding binding)
        {
            while (term is SqlBoundUnary { Operator: SqlUnaryOperator.Not } unary) { term = unary.Operand; }
            if (term is not (SqlBoundBinary or SqlBoundColumn)) { return false; }
            for (int i = 0; i < binding.Source.Columns.Count; i++)
            { if (SqlPredicateImplication.RejectsNull(term, binding.Offset + i)) { return true; } }
            return false;
        }
    }

    // A per-row index probe bypasses the access path of the inner table.
    internal static SqlJoinPlan WithoutEmptyProbes(SqlJoinPlan plan)
    {
        SqlJoinStep[]? steps = null;
        for (int i = 0; i < plan.Steps.Count; i++)
        {
            var step = plan.Steps[i];
            if (plan.Inputs[step.Binding].Access is SqlEmptyPath && (step.Access is not null || step.Hash is not null))
            { (steps ??= plan.Steps.CopyToArray())[i] = step with { Access = null, Hash = null }; }
        }
        return steps is null ? plan : plan with { Steps = steps };
    }
}
