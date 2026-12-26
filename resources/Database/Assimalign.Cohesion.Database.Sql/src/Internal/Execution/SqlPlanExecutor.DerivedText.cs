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
        { if (LeavesOutPairs(step)) { SqlPlanner.AddHashColumns(step.Condition!, read, plan.Columns); } }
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

    // A nested loop spools its inner rows, or reads a function again, where a hash cannot spill:
    // below DISTINCT and in a tree with a function. Every hash is complete before the first row
    // of the join, so a join on derived text or CHAR whose hash does not fit starts again as a loop.
    private async IAsyncEnumerable<object?[]> EnumerateTextJoinRowsAsync(SqlJoinPlan plan, SqlStatementContext statement,
        bool[] sharedColumns, [EnumeratorCancellation] CancellationToken cancellationToken,
        IReadOnlyDictionary<SqlDerivedRelation, List<object?[]>>? derivedRows,
        (int Binding, IReadOnlyList<object?[]> Rows)? dmlTarget, bool streamRoot, SqlDatabaseSession? spillOwner)
    {
        var rows = Start(plan);
        try
        {
            bool found;
            try { found = await rows.MoveNextAsync().ConfigureAwait(false); }
            catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == SqlExecutionException.StatementMemoryBudgetCode)
            {
                var pairs = ComparePairs(plan, statement.Metrics, fixedText: true);
                if (ReferenceEquals(pairs, plan)) { throw; }
                await rows.DisposeAsync().ConfigureAwait(false);
                rows = Start(pairs);
                found = await rows.MoveNextAsync().ConfigureAwait(false);
            }
            while (found)
            {
                yield return rows.Current;
                found = await rows.MoveNextAsync().ConfigureAwait(false);
            }
        }
        finally { await rows.DisposeAsync().ConfigureAwait(false); }

        IAsyncEnumerator<object?[]> Start(SqlJoinPlan started)
            => EnumerateJoinPlanRowsAsync(started, statement, sharedColumns, cancellationToken, derivedRows, dmlTarget, streamRoot, spillOwner)
                .GetAsyncEnumerator(cancellationToken);
    }

    private static bool HasTextHash(SqlJoinPlan plan)
    {
        bool found = false;
        for (int i = 0; i < plan.Steps.Count; i++) { found |= LeavesOutPairs(plan.Steps[i]); }
        if (!found) { return false; }
        for (int i = 0; i < plan.Columns.Count; i++) { if (IsFixedText(plan.Columns[i].Type)) { return true; } }
        return HasDerivedText(plan);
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

    // Runs the hash steps that read derived text, and with fixedText those that read a CHAR column,
    // as nested loops. Returns the plan itself when it has none.
    private static SqlJoinPlan ComparePairs(SqlJoinPlan plan, SqlStatementMetrics metrics, bool fixedText = false)
    {
        bool changed = false;
        var compared = new Dictionary<SqlJoinStep, SqlJoinStep>(ReferenceEqualityComparer.Instance);
        foreach (var step in plan.Steps)
        {
            var kept = step;
            if (LeavesOutPairs(step) && ReadsDerivedText(plan, step.Condition!, fixedText))
            {
                kept = metrics.CompareInsteadOfHash(step);
                changed = true;
            }
            compared.Add(step, kept);
        }
        return !changed ? plan : plan with { Steps = plan.Steps.MapToArray(step => compared[step]), Tree = plan.Tree?.ReplaceSteps(compared) };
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
