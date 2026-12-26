using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Costing resolves a snapshot-visible handle per execution. No statement
// parameters, ranges or posting handles enter the reusable bound plan.
internal sealed record SqlSpatialPath(SqlCatalogIndex Index, PostingIndex Posting, string Predicate,
    SpatialKeyRange[] Ranges, bool Overflow) : SqlAccessPath
{
    [global::System.Diagnostics.DebuggerBrowsable(global::System.Diagnostics.DebuggerBrowsableState.Never)]
    internal SqlSpatialComparisonCost? Comparison { get; init; }

    // All terms of the ranges and the overflow, when costing read them.
    [global::System.Diagnostics.DebuggerBrowsable(global::System.Diagnostics.DebuggerBrowsableState.Never)]
    internal IndexKey[]? Terms { get; init; }
}
