using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Unicode;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // A comparison fails when it reads half of a surrogate pair. Stored text never holds one.
    // Derived text can: it may come from a parameter, a literal or an application function. A
    // hash join and an early restriction leave out comparisons that the nested loop makes, and
    // the loop fails only when it reaches such a value. Look once at the text that they read,
    // before the first pair, and keep the nested loop for a statement that holds one.
    private SqlJoinPlan CheckDerivedText(SqlJoinPlan plan, SqlStatementContext statement,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows, CancellationToken token)
    {
        if (derivedRows is null || plan.Steps.Count == 0 || !HasDerivedText(plan)) { return plan; }
        var read = new HashSet<int>();
        foreach (var step in plan.Steps)
        {
            if (LeavesOutPairs(step)) { SqlPlanner.AddHashColumns(step.Condition!, read, plan.Columns); }
            // The WHERE may reach such a value for fewer pairs than the step, or for none.
            else if (step is SqlWhereJoinStep added) { read.UnionWith(added.Text); }
        }
        foreach (var input in plan.Inputs)
        { if (input is SqlDerivedTextInput { TextFilter: var filter }) { SqlPlanner.AddHashColumns(filter, read, plan.Columns); } }
        bool found = false;
        foreach (var binding in plan.Bindings)
        {
            if (binding.Source.Derived is not { } derived || !derivedRows.TryGetValue(derived, out var rows)) { continue; }
            var ordinals = new List<int>();
            for (int i = 0; i < binding.Source.Columns.Count; i++)
            { if (read.Contains(binding.Offset + i) && SqlPlanner.IsText(plan.Columns[binding.Offset + i].Type)) { ordinals.Add(i); } }
            if (ordinals.Count == 0) { continue; }
            found = true;
            // A function passes the text of its arguments on. They are the one row it holds.
            bool valid = derived.Query is SqlRowScanPlan { StreamsRows: true }
                ? ArgumentsHoldValidText(rows[0], token)
                : RowsHoldValidText(ReadRelation(binding.Source, statement, token, derivedRows), ordinals, token);
            if (!valid) { return ComparePairs(plan, statement.Metrics); }
        }
        return found ? RestrictDerivedText(plan) : plan;
    }

    // The first move completes every required build. A refusal here can retry
    // the bound order or a smaller plan without delivering a row twice. Only a
    // limited loop builds later, and KeepNestedLoopInner handles its refusal.
    private async IAsyncEnumerable<object?[]> EnumerateJoinRowsWithRestartAsync(SqlJoinPlan plan, SqlStatementContext statement,
        bool[] sharedColumns, [EnumeratorCancellation] CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows,
        bool streamRoot, SqlDatabaseSession? spillOwner)
    {
        var rows = Start(plan);
        SqlBoundExpression? moved = null;
        SqlExpressionEvaluator? evaluator = null;
        try
        {
            bool found;
            while (true)
            {
                try
                {
                    found = await rows.MoveNextAsync().ConfigureAwait(false);
                    break;
                }
                catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
                {
                    if (plan.Inputs[plan.FirstBinding] is OpenDriver open) { open.Used = false; }
                    var smaller = (plan as SqlSearchedJoinPlan)?.Fallback;
                    if (smaller is null)
                    {
                        smaller = KeepsFirstInput(plan) ? StartAtFirstInput(plan, statement.Metrics)
                            : ComparePairs(plan, statement.Metrics, fixedText: true);
                    }
                    else
                    {
                        // The caller checks the WHERE of the plan that it started, which leaves these conditions to its steps.
                        smaller = CheckDerivedText(smaller, statement, derivedRows, cancellationToken);
                        moved = smaller.Where;
                        evaluator = ExecutionEvaluator(null, cancellationToken);
                        if (statement.Metrics.Analysis((plan.Inputs[plan.FirstBinding] as OpenDriver)?.Owner ?? plan) is { } work) { work.WrittenOrderRuns++; }
                    }
                    if (ReferenceEquals(smaller, plan))
                    {
                        if (plan is SpoolJoinInners or SqlSearchedJoinPlan { Reordered: true } || plan.Tree is not null ||
                            plan.Steps.Count < 2 || !CanSpillNestedLoopRows(plan, spillOwner) ||
                            plan.Steps.Exists(static step => RequiresWrittenJoin(step.Condition))) { throw; }
                        smaller = new SpoolJoinInners(plan, failure);
                    }
                    plan = smaller;
                }
                await rows.DisposeAsync().ConfigureAwait(false);
                // An operand that waited for an outer row can be the first input of the plan that replaces its own.
                if (derivedRows is Dictionary<SqlDerivedRelation, List<object?[]>> cache &&
                    plan.Bindings[plan.FirstBinding].Source.Derived is SqlJoinOperand operand && !cache.ContainsKey(operand))
                { await OpenJoinOperandAsync(operand, cache, statement, cancellationToken).ConfigureAwait(false); }
                rows = Start(plan);
            }
            while (found)
            {
                if (evaluator is null || evaluator.Matches(moved, rows.Current)) { yield return rows.Current; }
                found = await rows.MoveNextAsync().ConfigureAwait(false);
            }
        }
        finally { await rows.DisposeAsync().ConfigureAwait(false); }

        IAsyncEnumerator<object?[]> Start(SqlJoinPlan started)
            => EnumerateJoinPlanRowsAsync(started, statement, sharedColumns, cancellationToken, derivedRows, streamRoot, spillOwner)
                .GetAsyncEnumerator(cancellationToken);
    }

    private static bool CanStartAgain(SqlJoinPlan plan)
    {
        if (plan is SqlSearchedJoinPlan { Fallback: not null } || KeepsFirstInput(plan)) { return true; }
        bool found = false;
        for (int i = 0; i < plan.Steps.Count; i++) { found |= LeavesOutPairs(plan.Steps[i]); }
        if (!found || CanCompareEveryPair(plan)) { return found; }
        for (int i = 0; i < plan.Columns.Count; i++) { if (IsFixedText(plan.Columns[i].Type)) { return true; } }
        return HasDerivedText(plan);
    }

    // A bound plan can swap the first pair and retain its original driver.
    private static bool KeepsFirstInput(SqlJoinPlan plan)
        => plan is { Tree: null, FirstBinding: 1 } and not SqlSearchedJoinPlan && plan.Steps[0].Access is null;

    // The hash of the first step holds the rows of the first table, so that step compares pairs. Later steps keep theirs.
    private static SqlJoinPlan StartAtFirstInput(SqlJoinPlan plan, SqlStatementMetrics? metrics)
    {
        var steps = new SqlJoinStep[plan.Steps.Count];
        for (int i = 0; i < steps.Length; i++) { steps[i] = plan.Steps[i]; }
        if (steps[0].Hash is not null) { steps[0] = metrics?.CompareInsteadOfHash(steps[0]) ?? steps[0] with { Hash = null }; }
        return plan with { FirstBinding = 0, Steps = steps };
    }

    // A loop can take the place of every hash in a flat join, and in a tree with conditions of the WHERE at its steps.
    private static bool CanCompareEveryPair(SqlJoinPlan plan)
    {
        if (plan.Tree is null) { return true; }
        for (int i = 0; i < plan.Steps.Count; i++) { if (plan.Steps[i] is SqlWhereJoinStep) { return true; } }
        return false;
    }

    private static bool IsFixedText(DatabaseTypeInfo type) => (type.ElementType ?? type).Type == DatabaseType.Character;

    private static bool HasDerivedText(SqlJoinPlan plan)
    {
        for (int i = 0; i < plan.Bindings.Count; i++)
        {
            var source = plan.Bindings[i].Source;
            if (source.Derived is null) { continue; }
            for (int j = 0; j < source.Columns.Count; j++) { if (SqlPlanner.IsText(source.Columns[j].Type)) { return true; } }
        }
        return false;
    }

    // FULL runs only as a hash join, and its hash fails for every value that a comparison refuses.
    private static bool LeavesOutPairs(SqlJoinStep step) => step.Hash is not null && step.Kind != SqlJoinType.FullOuter;

    private static bool RowsHoldValidText(IEnumerable<object?[]> rows, List<int> ordinals, CancellationToken token)
    {
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            foreach (int ordinal in ordinals) { if (!IsValidText(row[ordinal], token)) { return false; } }
        }
        return true;
    }

    // A method of its own: a closure over the token would cost every join an allocation.
    private static bool ArgumentsHoldValidText(object?[] arguments, CancellationToken token)
        => Array.TrueForAll(arguments, value => value is null or ValueType || IsValidText(value, token));

    private static bool IsValidText(object? value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return value switch
        {
            null => true,
            string text => Utf16.IsValid(text),
            SqlCharacter character => Utf16.IsValid(character.Value),
            SqlArray array => !SqlPlanner.IsText(array.Element) || Array.TrueForAll(array.Values, item => IsValidText(item, token)),
            _ => false,
        };
    }

    private static SqlJoinPlan RestrictDerivedText(SqlJoinPlan plan)
        => !plan.Inputs.Exists(input => input is SqlDerivedTextInput) ? plan : plan with
        {
            Inputs = plan.Inputs.MapToArray(input => input is SqlDerivedTextInput text
                ? text with { Filter = text.Filter is null ? text.TextFilter : new SqlBoundLogical(false, [text.Filter, text.TextFilter]) }
                : input),
        };

    // Runs the hash steps that read derived text as nested loops, and the steps that got a condition on such
    // text from the WHERE as they are written. A hash that does not fit starts again with fixedText: then the
    // text is valid, and the steps that read a CHAR column are loops as well, or every step where a loop can take
    // the place of each hash. Returns the plan itself when no step changes.
    private static SqlJoinPlan ComparePairs(SqlJoinPlan plan, SqlStatementMetrics metrics, bool fixedText = false)
    {
        bool changed = false, everyPair = fixedText && CanCompareEveryPair(plan);
        var compared = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
        foreach (var step in plan.Steps)
        {
            var kept = step;
            if (!fixedText && step is SqlWhereJoinStep { Text.Count: > 0 } added) { kept = metrics.CompareAsWritten(step, added.Written); }
            else if (LeavesOutPairs(step) && (everyPair || ReadsDerivedText(plan, step.Condition!, fixedText)))
            { kept = metrics.CompareInsteadOfHash(step); }
            changed |= !ReferenceEquals(kept, step);
            compared.Add(step, kept);
        }
        return !changed ? plan : plan with { Steps = plan.Steps.MapToArray(step => compared[step]), Tree = plan.Tree?.ReplaceSteps(compared) };
    }

    // The rows of a pulled input come one at a time, so nothing looks at their text before the join starts. A pair
    // with text that no comparison accepts is joined as the statement writes it, and only the WHERE can fail for it.
    private static SqlJoinStep PairStep(SqlJoinStep step, object?[] row, CancellationToken token)
    {
        if (step is not SqlWhereJoinStep added) { return step; }
        foreach (int ordinal in added.Text) { if (!IsValidText(row[ordinal], token)) { return added.Written; } }
        return step;
    }

    private static bool ReadsDerivedText(SqlJoinPlan plan, SqlBoundExpression condition, bool fixedText)
    {
        var read = new HashSet<int>();
        SqlPlanner.AddHashColumns(condition, read, plan.Columns);
        foreach (var binding in plan.Bindings)
        {
            if (binding.Source.Derived is null && !fixedText) { continue; }
            for (int i = binding.Offset; i < binding.Offset + binding.Source.Columns.Count; i++)
            {
                var type = plan.Columns[i].Type;
                if (read.Contains(i) && (binding.Source.Derived is null ? IsFixedText(type) : SqlPlanner.IsText(type))) { return true; }
            }
        }
        return false;
    }
}
