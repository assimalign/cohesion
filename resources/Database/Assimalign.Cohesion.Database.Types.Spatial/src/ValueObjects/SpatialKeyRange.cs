namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// An inclusive scan interval in unsigned cell key order. Encode both ends as big-endian UInt64.
/// </summary>
/// <param name="Start">The first key to include.</param>
/// <param name="End">The last key to include.</param>
public readonly record struct SpatialKeyRange(ulong Start, ulong End);
