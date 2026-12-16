namespace Assimalign.Cohesion.Database.Types.Spatial;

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
    /// The threshold is negative or nonfinite, or a candidate distance is negative or NaN.
    /// </summary>
    InvalidDistance = 2,

    /// <summary>
    /// Antipodal endpoints do not define a unique great-circle arc.
    /// </summary>
    AntipodalEdge = 3,

    /// <summary>
    /// The reference identifier is unsupported for the selected coordinate system.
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

    /// <summary>
    /// The index requires a nonempty planar box with increasing ordinates or the whole sphere for geography.
    /// </summary>
    InvalidExtent = 8,

    /// <summary>
    /// The position is outside the planar index extent.
    /// </summary>
    OutsideExtent = 9,

    /// <summary>
    /// The cell level must be between 0 and 30.
    /// </summary>
    InvalidLevel = 10,

    /// <summary>
    /// The cell limit must be between 1 and 64 on the plane or between 6 and 64 on the sphere.
    /// </summary>
    InvalidCoveringLimit = 11,
}
