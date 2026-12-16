namespace Assimalign.Cohesion.Database.Spatial;

/// <summary>
/// Identifies a failure of a spatial operation.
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

    /// <summary>
    /// Antipodal endpoints do not define a unique great-circle arc.
    /// </summary>
    AntipodalEdge = 3,

    /// <summary>
    /// WGS84 geography requires SRID 4326 or 0.
    /// </summary>
    UnsupportedSrid = 4,

    /// <summary>
    /// The sphere radius must be finite and positive.
    /// </summary>
    InvalidRadius = 5,

    /// <summary>
    /// Longitude must be in [-180,180] and latitude in [-90,90].
    /// </summary>
    InvalidPosition = 6,

    /// <summary>
    /// A ring dividing the sphere in half has no smaller side.
    /// </summary>
    AmbiguousHemisphere = 7,
}
