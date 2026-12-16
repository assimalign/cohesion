namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// The nearest entries found by a spatial cell search and the extent of its scan.
/// </summary>
/// <param name="Matches">Distinct entries ordered by ascending distance, then ascending unsigned entry reference.</param>
/// <param name="Candidates">The number of visible entries consumed, including repeated references.</param>
/// <param name="LimitReached">Whether the candidate limit ended the scan, so the matches may be incomplete.</param>
public readonly record struct SpatialNearestResult(SpatialNearestMatch[] Matches, int Candidates, bool LimitReached);
