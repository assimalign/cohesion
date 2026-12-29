using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    // Each output row waits for its correlated subqueries, so such an output is collected in memory.
    private bool HasCorrelatedWindowOutput(SqlWindowAggregatePlan plan)
        => _subqueryValues is { HasCorrelatedQueries: true } &&
            (plan.Projections.Exists(projection => HasRetentionSubquery(projection.Value)) ||
            plan.OrderBy.Exists(order => HasRetentionSubquery(order.Key)));

    // A window in memory moves to a file by starting again. After an expression that can run only
    // once it could only be refused, so it asks for its memory before its first expression runs.
    // The request counts the rows as one partition and repeats what the evaluation reserves.
    private void AdmitWindow(SqlWindowAggregatePlan plan, int rows, SqlWindowMemory.Stage memory)
    {
        bool restarts = CanRestartWindow(plan);
        memory.RunsOnce = !restarts || !CanRestartWindowOutput(plan);
        // Any other output can continue in a file.
        bool keepsOutput = plan.OrderBy.Count > 0 || plan.IsDistinct || HasCorrelatedWindowOutput(plan);
        if (!memory.RunsOnce || restarts && !keepsOutput) { return; }
        WindowNeed keys = default, results = default, need = default;
        foreach (var group in plan.Groups)
        {
            if (!group.SortShared)
            {
                int count = group.Partition.Count + group.Ordering.Count;
                keys = new WindowNeed(0, 128L + 64L * count + (32L + 8L * count) * rows);
                foreach (var key in group.Partition) { keys += ComputedNeed(key.Key, rows); }
                foreach (var key in group.Ordering) { keys += ComputedNeed(key.Key, rows); }
            }
            results += WindowResultNeed(group, rows);
            need = WindowNeed.Larger(need, keys + results + WindowStateNeed(group, rows));
        }
        if (keepsOutput)
        {
            if (plan.Groups[^1].HasGroupColumn) { keys = default; }
            need = WindowNeed.Larger(need, keys + results + WindowOutputNeed(plan, rows));
        }
        memory.Require(need.Objects, need.Bytes);
    }

    // The rows of a partition go to an index of their own when it does not fit. The keys are here already.
    private static void AdmitWindowPartition(SqlWindowGroup group, int rows, SqlWindowMemory memory)
    {
        if (CanRestartWindowPartition(group)) { return; }
        var need = new WindowNeed(0, 152L + 12L * rows) + WindowResultNeed(group, rows) + WindowStateNeed(group, rows);
        memory.Require(need.Objects, need.Bytes);
    }

    private static WindowNeed WindowResultNeed(SqlWindowGroup group, long rows)
    {
        WindowNeed need = default;
        foreach (var function in group.Functions)
        {
            // These hand on the value of another row.
            if (function.Name is "LAG" or "LEAD" or "FIRST_VALUE" or "LAST_VALUE" or "NTH_VALUE" && function.Arguments[0] is SqlBoundColumn) { continue; }
            // Without an order and a frame the rows of a partition share one result.
            need += WindowNeed.Values(function.Type, function.Aggregate is not null && function.Frame is null && group.Ordering.Count == 0 ? 1 : rows);
        }
        return need;
    }

    private static WindowNeed WindowStateNeed(SqlWindowGroup group, long rows)
    {
        // The peers of every row, and the fixed state of each function.
        var need = new WindowNeed(0, 936L + 208L * group.Functions.Count + 8L * rows);
        foreach (var function in group.Functions)
        {
            if (function.Aggregate is not { } aggregate) { continue; }
            if (SqlStandardLibrary.IgnoresWindowOrdering(aggregate.Function))
            {
                // A moving frame keeps the arguments. It never evaluates an expression that can run only once.
                if (aggregate.Arguments.Exists(WindowRestartSensitive) || WindowRestartSensitive(aggregate.Filter)) { continue; }
                need += new WindowNeed(0, (function.Name is "MIN" or "MAX" ? 13L : 9L) * rows);
                foreach (var argument in aggregate.Arguments) { need += ComputedNeed(argument, rows); }
            }
            else if (aggregate.OrderBy.Count > 0)
            { need += new WindowNeed(0, (184L + 56L * (aggregate.Arguments.Length + aggregate.OrderBy.Count)) * rows); }
        }
        return need;
    }

    private static WindowNeed WindowOutputNeed(SqlWindowAggregatePlan plan, long rows)
    {
        if (!plan.IsDistinct && plan.Limit is { } limit && limit.Count < rows)
        { rows = Math.Min(rows, limit.Count + Math.Min(plan.Offset?.Count ?? 0, rows)); }
        var need = new WindowNeed(rows, (48L + 8L * plan.Projections.Count) * rows);
        foreach (var projection in plan.Projections) { need += ComputedNeed(projection.Value, rows, projection.Type); }
        if (plan.OrderBy.Count > 0)
        {
            need += new WindowNeed(rows, (72L + 8L * plan.OrderBy.Count) * rows);
            foreach (var order in plan.OrderBy) { need += ComputedNeed(order.Key, rows); }
        }
        return plan.IsDistinct ? need + new WindowNeed(0, 64L * rows) : need;
    }

    // A column, an output or a constant hands on a value that has its place already.
    private static WindowNeed ComputedNeed(SqlBoundExpression? expression, long rows, DatabaseType type = DatabaseType.Null)
        => expression is null or SqlBoundColumn or SqlBoundSlot or SqlBoundConstant or SqlBoundParameter
            ? default : WindowNeed.Values(type, rows);

    /// <summary>
    /// The values that a window still has to keep, and the bytes of all that it keeps.
    /// </summary>
    private readonly record struct WindowNeed(long Objects, long Bytes)
    {
        // The size of a text, an array or a document is not known before it is computed.
        // Such a value counts like a number, so the request is never above the real need.
        internal static WindowNeed Values(DatabaseType type, long count)
            => new(count, (type is DatabaseType.Decimal or DatabaseType.DateTimeOffset or DatabaseType.Guid ? 32L : 24L) * count);

        internal static WindowNeed Larger(WindowNeed left, WindowNeed right)
            => new(Math.Max(left.Objects, right.Objects), Math.Max(left.Bytes, right.Bytes));

        public static WindowNeed operator +(WindowNeed left, WindowNeed right)
            => new(left.Objects + right.Objects, left.Bytes + right.Bytes);
    }
}
