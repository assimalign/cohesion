namespace Assimalign.Cohesion.Database.Spatial;

/// <summary>
/// Identifies a failure of a planar operation.
/// </summary>
public enum SpatialErrorCode
{
    /// <summary>
    /// The operands have different spatial reference identifiers.
    /// </summary>
    MixedSrid = 1,

    /// <summary>
    /// The distance threshold is negative or nonfinite.
    /// </summary>
    InvalidDistance = 2,
}
