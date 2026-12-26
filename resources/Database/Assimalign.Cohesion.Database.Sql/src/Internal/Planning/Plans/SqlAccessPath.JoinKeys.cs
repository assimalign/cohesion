using System.Collections.Generic;

using Assimalign.Cohesion.Database.Indexing;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Reads the rows of the table that a join starts at by the values that a route found, each through an index.
/// </summary>
/// <param name="Route">The way that led to the keys.</param>
/// <param name="Keys">The distinct keys of the index of the route's last step.</param>
/// <param name="Estimate">The number of rows that have these keys.</param>
/// <param name="Own">The table's own path, for an index that is gone when the rows are read.</param>
internal sealed record SqlJoinKeysPath(SqlJoinRoute Route, IReadOnlyCollection<object?[]> Keys, BTreeRangeCount Estimate,
    SqlAccessPath Own) : SqlAccessPath;
