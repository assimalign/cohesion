namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// The first topological validity condition observed during a depth-first inspection.
/// </summary>
public enum SpatialValidity
{
    /// <summary>
    /// The shape satisfies the validity rules of the selected model.
    /// </summary>
    Valid,
    /// <summary>
    /// A line or ring has too few distinct positions.
    /// </summary>
    TooFewPoints,
    /// <summary>
    /// A ring ends at a different position from its start.
    /// </summary>
    RingNotClosed,
    /// <summary>
    /// A ring crosses, overlaps or touches itself, or two rings cross or overlap.
    /// </summary>
    SelfIntersection,
    /// <summary>
    /// A hole has points outside its shell.
    /// </summary>
    HoleOutsideShell,
    /// <summary>
    /// Two holes have intersecting interiors.
    /// </summary>
    NestedHoles,
    /// <summary>
    /// A cycle of ring contacts disconnects the polygon interior.
    /// </summary>
    DisconnectedInterior,
    /// <summary>
    /// Two members of a multipolygon share an edge or have intersecting interiors.
    /// </summary>
    OverlappingPolygons,
    /// <summary>
    /// A geographic edge has antipodal endpoints.
    /// </summary>
    AntipodalEdge,
    /// <summary>
    /// A geographic ring has no smaller side.
    /// </summary>
    AmbiguousHemisphere,
}
