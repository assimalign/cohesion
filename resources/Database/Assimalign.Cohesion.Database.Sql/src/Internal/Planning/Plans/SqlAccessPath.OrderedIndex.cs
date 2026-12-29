namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A proven key order that permits SELECT to omit its sort.
/// </summary>
internal sealed record SqlOrderedIndexPath(SqlCatalogIndex Index, SqlKeySet Keys, bool Reverse, string? Proof)
    : SqlIndexSeekPath(Index, Keys);
