namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A seek whose subset completeness was proved at binding time.
/// </summary>
internal sealed record SqlPartialIndexSeekPath(SqlCatalogIndex Index, SqlKeySet Keys, string Proof)
    : SqlIndexSeekPath(Index, Keys);
