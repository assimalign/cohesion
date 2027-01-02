namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A flat join with its search evidence and a possible restart in written order.
/// </summary>
internal record SqlSearchedJoinPlan : SqlJoinPlan
{
    internal SqlSearchedJoinPlan(SqlJoinPlan original, int states, int partitions, double cost,
        string order, bool reordered) : base(original)
    {
        States = states;
        Partitions = partitions;
        SearchCost = cost;
        ChosenOrder = order;
        Reordered = reordered;
    }

    internal int States { get; }
    internal int Partitions { get; }
    internal double SearchCost { get; }
    internal string ChosenOrder { get; }
    internal bool Reordered { get; }

    /// <summary>
    /// Gets the plan that runs when the rows that this plan keeps do not fit.
    /// </summary>
    internal SqlJoinPlan? Fallback { get; init; }

    /// <summary>
    /// Gets the row counts in binding order, followed by owner page counts when the
    /// search priced pages. A null value uses only <see cref="SqlJoinPlan.InputEstimates"/>.
    /// </summary>
    internal double[]? InputSizes { get; init; }

    /// <summary>
    /// Gets the price of the chosen order when all the rows that it keeps fit in memory.
    /// </summary>
    internal double FittingCost { get; init; }

    /// <summary>
    /// Gets the rows that the search expects the join to return, before DISTINCT, OFFSET and LIMIT.
    /// </summary>
    internal double JoinedRows { get; init; }
}
