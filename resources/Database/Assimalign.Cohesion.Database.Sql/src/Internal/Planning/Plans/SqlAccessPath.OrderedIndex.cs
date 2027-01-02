namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A key order used by a sort, group or duplicate filter.
/// </summary>
internal sealed record SqlOrderedIndexPath(SqlCatalogIndex Index, SqlKeySet Keys, bool Reverse, string? Proof)
    : SqlIndexSeekPath(Index, Keys)
{
    internal SqlReadStrategy? Strategy { get; init; }
}

// The identity of a driver row can delimit groups even in record-page order.
internal sealed record SqlGroupedScanPath(SqlReadStrategy Strategy) : SqlScanPath;
