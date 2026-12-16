namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// A visible entry ranked by its distance from a spatial query position.
/// </summary>
/// <param name="EntryReference">The model's unsigned reference to the matching entry.</param>
/// <param name="Distance">The exact nonnegative distance supplied by the caller in the units of the index's metric.</param>
public readonly record struct SpatialNearestMatch(ulong EntryReference, double Distance);
