using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A join whose WHERE leads from other tables to the rows of one of its first two tables. An ordinary join has no routes.
/// </summary>
internal sealed record SqlRoutedJoinPlan : SqlJoinPlan
{
    internal SqlRoutedJoinPlan(SqlJoinPlan source, IReadOnlyList<SqlJoinRoute> routes, int target, SqlJoinStep firstStep)
        : base(source)
    {
        Routes = routes;
        Target = target;
        FirstStep = firstStep;
    }

    internal IReadOnlyList<SqlJoinRoute> Routes { get; }

    /// <summary>
    /// The table that the routes lead to. The join starts there when it uses a route.
    /// </summary>
    internal int Target { get; }

    /// <summary>
    /// The first step of the join that starts there.
    /// </summary>
    internal SqlJoinStep FirstStep { get; }
}
