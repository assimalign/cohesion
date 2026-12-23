namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The constant-time reconciliation marker for an ordered declared-script set.
/// The digest covers ordered script names and body digests. The generation records successful reconciliation.
/// </summary>
internal sealed record SqlCatalogScriptState(string ContentHash, ulong Generation);
