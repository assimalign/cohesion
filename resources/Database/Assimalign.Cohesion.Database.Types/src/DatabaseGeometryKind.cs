namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// Identifies a two-dimensional shape using its OGC well-known binary type number.
/// </summary>
public enum DatabaseGeometryKind : byte
{
    /// <summary>
    /// A single position.
    /// </summary>
    Point = 1,
    /// <summary>
    /// A sequence of connected segments.
    /// </summary>
    LineString = 2,
    /// <summary>
    /// An exterior ring followed by zero or more interior rings.
    /// </summary>
    Polygon = 3,
    /// <summary>
    /// A collection of points.
    /// </summary>
    MultiPoint = 4,
    /// <summary>
    /// A collection of line strings.
    /// </summary>
    MultiLineString = 5,
    /// <summary>
    /// A collection of polygons.
    /// </summary>
    MultiPolygon = 6,
    /// <summary>
    /// An ordered collection of arbitrary geometries.
    /// </summary>
    GeometryCollection = 7,
}
