using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Protocol;

/// <summary>
/// An immutable point with a coordinate reference system and an optional third ordinate.
/// </summary>
public sealed record GraphPoint
{
    private GraphPoint(int srid, DatabaseCoordinate coordinate, double? z)
        => (Srid, Coordinate, Z) = (srid, coordinate, z);

    /// <summary>
    /// Gets the spatial reference identifier.
    /// </summary>
    public int Srid { get; }

    /// <summary>
    /// Gets the canonical coordinate reference system name.
    /// </summary>
    public string Crs => Srid switch
    {
        4326 => "wgs-84", 4979 => "wgs-84-3d", 7203 => "cartesian", 9157 => "cartesian-3d",
        _ => "unspecified",
    };

    /// <summary>
    /// Gets the shared horizontal coordinate.
    /// </summary>
    public DatabaseCoordinate Coordinate { get; }

    /// <summary>
    /// Gets the first ordinate, longitude for WGS-84.
    /// </summary>
    public double X => Coordinate.X;

    /// <summary>
    /// Gets the second ordinate, latitude for WGS-84.
    /// </summary>
    public double Y => Coordinate.Y;

    /// <summary>
    /// Gets the third ordinate, height for WGS-84, or null for a two-dimensional point.
    /// </summary>
    public double? Z { get; }

    /// <summary>
    /// Creates a finite point. WGS-84 longitudes wrap into the range from -180 to 180.
    /// </summary>
    /// <param name="srid">0 for unspecified, 4326 or 4979 for WGS-84, 7203 or 9157 for Cartesian.</param>
    /// <param name="x">First ordinate.</param>
    /// <param name="y">Second ordinate.</param>
    /// <param name="z">Required for 4979 and 9157, optional for 0, otherwise absent.</param>
    /// <returns>The validated point.</returns>
    /// <exception cref="ArgumentException">Invalid reference, dimension or ordinate. Data contains Code CG03003.</exception>
    public static GraphPoint Create(int srid, double x, double y, double? z = null)
    {
        if (srid is not (0 or 4326 or 4979 or 7203 or 9157) ||
            srid != 0 && z.HasValue != (srid is 4979 or 9157) ||
            !double.IsFinite(x) || !double.IsFinite(y) || z is { } third && !double.IsFinite(third) ||
            srid is 4326 or 4979 && y is < -90 or > 90)
        {
            throw new ArgumentException(ErrorMessages.PointInvalid) { Data = { [nameof(Diagnostic.Code)] = "CG03003" } };
        }
        if (srid is 4326 or 4979)
        {
            x %= 360;
            if (x > 180) { x -= 360; }
            else if (x < -180) { x += 360; }
        }
        return new(srid, new DatabaseCoordinate(x, y), z == 0 ? 0 : z);
    }
}
