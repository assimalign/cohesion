using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// What a linear join search knows about a join of up to 64 tables. A set of tables is a bit mask.
/// </summary>
/// <param name="Inputs">The tables in written order.</param>
/// <param name="Classes">The columns that equalities between tables connect.</param>
/// <param name="Conditions">The other conditions on two and more tables.</param>
/// <param name="Limit">The rows that the statement reads from the join, or infinity.</param>
internal record SqlLinearJoinGraph(SqlLinearJoinInput[] Inputs, SqlLinearJoinClass[] Classes, SqlLinearJoinCondition[] Conditions, double Limit)
{
    // Only the group is permuted. Its bits retain the binding ordinals of the statement.
    internal ulong Group { get; init; } = ulong.MaxValue >> (64 - Inputs.Length);

    // LEFT steps contribute at least one row per incoming row, even on an empty read.
    internal ulong Optional { get; init; }

    /// <summary>
    /// Gets the bytes that all rows together may take that the join keeps.
    /// </summary>
    public double Memory { get; init; } = double.PositiveInfinity;

    /// <summary>
    /// Gets what happens to a table that does not fit beside the others, <see cref="SqlLinearJoinSearch.Spills"/> or
    /// <see cref="SqlLinearJoinSearch.Fails"/>.
    /// </summary>
    public double Overflow { get; init; } = SqlLinearJoinSearch.Fails;

    /// <summary>
    /// Gets the tables that are known to be small.
    /// </summary>
    public ulong Small { get; } = SmallOf(Inputs);

    private static ulong SmallOf(SqlLinearJoinInput[] inputs)
    {
        ulong small = 0;
        for (int input = 0; input < inputs.Length; input++) { if (inputs[input].IsSmall) { small |= 1ul << input; } }
        return small;
    }
}

/// <summary>
/// A table of a linear join search.
/// </summary>
/// <param name="ReadCost">The cost of one read of the table with its own conditions.</param>
/// <param name="Kept">The rows that its own conditions keep.</param>
/// <param name="IsSmall">Whether the read is known to return so few rows that a comparison with each is as good as a hash.</param>
/// <param name="Bytes">The memory that these rows take when the join keeps them.</param>
/// <param name="Partners">The tables with a column that has to equal one of this table.</param>
/// <param name="Indexes">The indexes whose first column has to equal a column of another table.</param>
internal readonly record struct SqlLinearJoinInput(double ReadCost, double Kept, bool IsSmall, double Bytes, ulong Partners, SqlLinearJoinIndex[] Indexes)
{
    /// <summary>
    /// Gets the natural logarithm of the kept rows.
    /// </summary>
    public double LogKept { get; } = Math.Log(Kept);

    /// <summary>
    /// Gets the chance that there is a kept row when so many are expected.
    /// </summary>
    public double Chance { get; } = 1 - Math.Exp(-Kept);

    /// <summary>
    /// Gets the part of the work of building a hash that one run of the join pays.
    /// </summary>
    public double BuildShare { get; init; } = 1;
}

/// <summary>
/// An index that can find the rows of a table for one row of the join.
/// </summary>
/// <param name="Givers">The tables that can give a value, for each leading column.</param>
/// <param name="Fetched">The rows that a seek finds, by the number of its leading columns less one.</param>
/// <param name="Covered">Whether a leaf supplies the input without fetching a row.</param>
internal readonly record struct SqlLinearJoinIndex(ulong[] Givers, double[] Fetched, bool Covered = false)
{
    internal SqlLoopRead? Read { get; init; }
    internal bool InStep { get; init; }

    /// <summary>
    /// Gets the cost of a seek with the values that the tables of a set give.
    /// </summary>
    /// <param name="before">The set of tables.</param>
    /// <returns>The cost, or infinity when no table of the set gives the first column.</returns>
    public double ProbeCost(ulong before)
    {
        return ProbeCost(before, 1, 1);
    }

    internal double ProbeCost(ulong before, double probes, double outer)
    {
        int columns = 0;
        while (columns < Givers.Length && (Givers[columns] & before) != 0) { columns++; }
        if (columns == 0) { return double.PositiveInfinity; }
        double matches = Fetched[columns - 1];
        if (Read is { } read) { return read.Work(probes, outer, matches, Covered, InStep); }
        return probes * (SqlLinearJoinSearch.SeekCost + matches *
            (Covered ? SqlLinearJoinSearch.ScanCost : SqlLinearJoinSearch.FetchCost));
    }
}

// An ordered loop crosses the gaps between successive runs. Charge the first
// descent in full and cap the intervening entries at a fresh descent per key.
internal sealed record SqlLoopRead(double Rows, double Pages, double Cache, double Changes)
{
    internal double Work(double probes, double outer, double matches, bool covered, bool inStep)
    {
        double descent = SqlLinearJoinSearch.SeekCost;
        double work = probes * descent;
        if (inStep && probes > 1)
        {
            double gap = Math.Max(0, Rows / outer - matches);
            work = descent + (probes - 1) * Math.Min(descent, gap * SqlLinearJoinSearch.ScanCost);
        }
        double fetched = probes * matches;
        double changes = inStep ? Changes : Math.Max(Changes, 1 / Math.Max(1, matches));
        double price = covered ? SqlLinearJoinSearch.ScanCost :
            SqlPlanExecutor.AdjacentFetch + changes * (SqlPlanExecutor.ScatteredFetch - SqlPlanExecutor.AdjacentFetch);
        return work + fetched * price + SqlPlanExecutor.PageMisses(Pages, Cache, fetched * changes) *
            SqlPlanExecutor.FetchMiss;
    }
}

/// <summary>
/// Columns that equalities between tables connect, directly or over other columns.
/// </summary>
/// <param name="Inputs">The table of each column.</param>
/// <param name="LogDistinct">The natural logarithm of the number of different values in each column.</param>
/// <param name="Links">The columns that the statement compares each column with, as a mask of positions in this class.</param>
internal readonly record struct SqlLinearJoinClass(int[] Inputs, double[] LogDistinct, ulong[] Links);

/// <summary>
/// A share of the joined rows that a condition keeps as soon as its tables are joined.
/// </summary>
/// <param name="Inputs">The tables that the condition needs.</param>
/// <param name="LogShare">The natural logarithm of the share. Above zero it corrects the shares of several equalities that together name a key.</param>
internal readonly record struct SqlLinearJoinCondition(ulong Inputs, double LogShare)
{
    // A computed equality can compare a single input to a whole expression
    // over its predecessors. Only this input can build the hash.
    internal ulong HashInput { get; init; }

    /// <summary>
    /// Gets whether a condition has all its tables for the first time when a set of tables grows.
    /// </summary>
    /// <param name="before">The set before.</param>
    /// <param name="after">The set after.</param>
    /// <returns><see langword="true"/> when the condition belongs to the step.</returns>
    public bool Joins(ulong before, ulong after) => (Inputs & ~after) == 0 && (Inputs & ~before) != 0;
}

/// <summary>
/// A table that a linear join adds.
/// </summary>
/// <param name="Input">The table.</param>
/// <param name="Method">How the join finds the rows of the table: by the index of this number, by a hash or by a loop.</param>
internal readonly record struct SqlLinearJoinStep(int Input, int Method);

/// <summary>
/// The order that a linear join search found.
/// </summary>
/// <param name="Steps">The tables in the order of the join.</param>
/// <param name="Cost">The cost of the join.</param>
/// <param name="States">The sets of tables that the search looked at.</param>
/// <param name="Evaluations">The steps whose cost the search compared.</param>
internal readonly record struct SqlLinearJoinResult(SqlLinearJoinStep[] Steps, double Cost, int States, int Evaluations);

/// <summary>
/// The search prices the fixed suffix after choosing the leading group. Each
/// opening saves the incoming estimate. A block preserves at least that many
/// rows when it closes, even when an interior join has no matches.
/// </summary>
internal sealed record SqlBlockJoinGraph : SqlLinearJoinGraph
{
    internal SqlBlockJoinGraph(SqlLinearJoinGraph graph, IReadOnlyList<SqlJoinStep> steps)
        : base(graph) { Steps = steps; }

    private IReadOnlyList<SqlJoinStep> Steps { get; }

    internal double Extend(int input, double before, double after, Span<double> starts)
    {
        if (Steps[input - 1] is not SqlBlockStep step) { return Math.Max(before, after); }
        if (step.Opens is not null) { starts[input] = before; }
        if (step.Closes is not null)
        {
            foreach (var block in step.Closes) { after = Math.Max(after, starts[block.Start]); }
        }
        return after;
    }
}
