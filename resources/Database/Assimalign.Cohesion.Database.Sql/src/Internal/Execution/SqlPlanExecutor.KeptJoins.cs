using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// A run of a subquery that begins with a key of an outer row needs few rows of its joined tables. The
// statement reads such a table once and gives each run the rows that its join can use, in the order in
// which the join would read them.
internal sealed partial class SqlPlanExecutor
{
    /// <summary>
    /// Finds the rows that the hash table of a step would give for a row: the last row of the table first.
    /// </summary>
    /// <returns>The rows, or null when the run must build its hash table.</returns>
    private List<object?[]>? ReadKeptInner(SqlJoinPlan plan, int level, object?[] outer, SqlStatementContext statement, CancellationToken token)
    {
        if (FindKeptJoin(plan, level, statement) is not { Inner: { } path, Keys: { } keys } ||
            ReadKeptTable(plan, InnerBinding(plan, level), path, statement, token) is not { } rows) { return null; }
        var found = new List<object?[]>();
        if (keys.TryHash(outer, keys.OuterOrdinals, out int hash))
        {
            for (int entry = rows.First(hash); entry >= 0; entry = rows.Next(entry)) { found.Add(rows.RowAt(entry)); }
        }
        found.Reverse();
        return found;
    }

    /// <summary>
    /// Finds the rows of the first input that have a partner in the second one, in the order of the scan.
    /// </summary>
    /// <param name="partners">The rows of the second input.</param>
    private static List<object?[]> ReadKeptDriver((SqlKeyedRows Rows, SqlHashJoinPath Keys) driver, IEnumerable<object?[]> partners)
    {
        var (rows, keys) = driver;
        var hashes = new HashSet<int>();
        var entries = new List<int>();
        foreach (var partner in partners)
        {
            if (!keys.TryHash(partner, keys.InnerOrdinals, out int hash) || !hashes.Add(hash)) { continue; }
            for (int entry = rows.First(hash); entry >= 0; entry = rows.Next(entry)) { entries.Add(entry); }
        }
        entries.Sort();
        return entries.ConvertAll(rows.RowAt);
    }

    private (SqlKeyedRows Rows, SqlHashJoinPath Keys)? OpenKeptDriver(SqlJoinPlan plan, SqlStatementContext statement, CancellationToken token)
    {
        if (FindKeptJoin(plan, 0, statement) is not { Driver: { } path, Keys: { } keys }) { return null; }
        var kept = statement.Metrics.Spill!.Kept!;
        // Nothing limits the rows of a second input that is not kept, and the list of partners is not charged to the statement.
        if (plan.Inputs[InnerBinding(plan, 0)].Access is SqlKeyedRowsPath partners && kept.Find(partners)?.IsRefused == true)
        {
            kept.Find(path)?.Refuse();
            return null;
        }
        return ReadKeptTable(plan, plan.FirstBinding, path, statement, token) is { } rows ? (rows, keys) : null;
    }

    // The whole table at once, as a hash table is built. Null in the first run, and when it does not fit.
    private SqlKeyedRows? ReadKeptTable(SqlJoinPlan plan, int binding, SqlKeyedRowsPath path, SqlStatementContext statement, CancellationToken token)
    {
        var table = plan.Bindings[binding].Source.Table!;
        if (statement.Metrics.Spill!.Kept!.Begin(path, table, plan.Bindings[binding].IsTarget) is not { } scan) { return null; }
        scan.Open(KeyedSource(scan, statement, token));
        ReadToKey(scan, ExecutionEvaluator(null, token), null, token);
        return scan.Rows;
    }

    /// <summary>
    /// Finds what a step can keep. Null for a join that no outer row gives a key.
    /// </summary>
    private SqlKeptJoin? FindKeptJoin(SqlJoinPlan plan, int level, SqlStatementContext statement)
    {
        if (!HasOuterKey(plan)) { return null; }
        var kept = statement.Metrics.BeginSpill().Kept ??= new SqlKeptRows(statement.Metrics, _definitions.StatementMemoryBudget);
        var step = plan.Steps[level];
        int inner = InnerBinding(plan, level);
        // A run that starts again at the other table turns the first step around, and what the step keeps is not made for that.
        if (kept.FindJoin(step) is { } known) { return known.Binding == inner ? known : null; }

        var keys = step.Hash ?? (level == 0 ? SqlPlanner.HashKeys(step.Condition, plan.Bindings, plan.Columns, inner) : null);
        if (keys is null || keys.Computed) { return kept.AddJoin(step, new SqlKeptJoin(null, null, null, inner)); }
        // A step that seeks an index reads no more than it needs.
        var build = step.Hash is not null && IsWholeTable(inner) ? Path(inner, keys.InnerOrdinals, plan.Bindings[inner].Offset) : null;
        // Do not enumerate the outer-key range to find partners of a constant
        // seek that already probes them by index (possibly by a unique key).
        var driver = level == 0 && step.Kind == SqlJoinType.Inner && IsWholeTable(plan.FirstBinding) &&
            (step.Access is null || IsWholeScan(plan.Inputs[plan.FirstBinding].Access)) && IsOuterKey(plan.Inputs[inner].Access)
            ? Path(plan.FirstBinding, keys.OuterOrdinals, 0) : null;
        return kept.AddJoin(step, new SqlKeptJoin(keys, build, driver, inner));

        bool IsWholeTable(int binding) => plan.Bindings[binding].Source.Table is not null &&
            (IsWholeScan(plan.Inputs[binding].Access) || plan.Inputs[binding].Access is SqlIndexSeekPath { IsUniqueEquality: false });

        SqlKeyedRowsPath Path(int binding, int[] ordinals, int offset)
        {
            var columns = new SqlRowKey[ordinals.Length];
            for (int i = 0; i < columns.Length; i++)
            {
                var column = new SqlBoundColumn(ordinals[i] + offset);
                columns[i] = new SqlRowKey(column, column, keys.Collations[i], false);
            }
            return new SqlKeyedRowsPath(columns, plan.Inputs[binding].Filter is { } filter ? [filter] : [], true, plan.Bindings[binding].Offset)
                .WithSource(plan.Inputs[binding].Access);
        }
    }

    private static bool HasOuterKey(SqlJoinPlan plan)
    {
        for (int i = 0; i < plan.Inputs.Count; i++) { if (IsOuterKey(plan.Inputs[i].Access)) { return true; } }
        return false;
    }

    private static bool IsOuterKey(SqlAccessPath access) => access is SqlKeyedRowsPath or SqlOuterSeekPath;

    // A table whose rows a run finds by a key of the outer row is not read whole.
    private static bool IsWholeScan(SqlAccessPath access) => access is SqlScanPath && !IsOuterKey(access);

    // The first step of two inputs reads them in either order.
    private static int InnerBinding(SqlJoinPlan plan, int level)
        => level == 0 && plan is not SqlSearchedJoinPlan && plan.FirstBinding == 1 ? 0 : plan.Steps[level].Binding;
}
