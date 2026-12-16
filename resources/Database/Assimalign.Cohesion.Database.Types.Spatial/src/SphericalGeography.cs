using System;
using System.Threading;

using Assimalign.Cohesion.Database.Types.Spatial.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// Spherical measurements and geography relations on minor great-circle arcs.
/// Use IsValid before querying shapes of unknown validity.
/// </summary>
public static class SphericalGeography
{
    /// <summary>
    /// Earth radius in metres for MongoDB 2dsphere.
    /// </summary>
    public const double MongoDbRadius = 6_378_100;

    /// <summary>
    /// Earth radius in metres for Neo4j geographic point distance.
    /// </summary>
    public const double Neo4jRadius = 6_378_140;

    /// <summary>
    /// Mean WGS84 radius in metres for PostGIS spherical measurements.
    /// </summary>
    public const double PostGisRadius = Geodesic.Major * (1 - Geodesic.Flattening / 3);

    /// <summary>
    /// Checks geography topology, including simplicity, holes and unique minor arcs.
    /// </summary>
    /// <param name="geography">The geographic shape.</param>
    /// <param name="reason">The first failed condition, or Valid.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True for a valid geography, including an empty geography.</returns>
    /// <exception cref="ArgumentNullException">The geography is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool IsValid(DatabaseGeography geography, out SpatialValidity reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geography);
        try { reason = SphericalValidity.Check(geography.Geometry, cancellationToken); }
        catch (SpatialException error) when (error.Code == SpatialErrorCode.AntipodalEdge)
        {
            reason = SpatialValidity.AntipodalEdge;
        }
        catch (SpatialException error) when (error.Code == SpatialErrorCode.AmbiguousHemisphere)
        {
            reason = SpatialValidity.AmbiguousHemisphere;
        }
        return reason == SpatialValidity.Valid;
    }

    /// <summary>
    /// Measures the shorter great-circle distance between two positions.
    /// </summary>
    /// <param name="a">First longitude and latitude in degrees.</param>
    /// <param name="b">Second longitude and latitude in degrees.</param>
    /// <param name="radius">Finite positive sphere radius.</param>
    /// <returns>The distance in radius units.</returns>
    /// <exception cref="SpatialException">A position or the radius is invalid.</exception>
    public static double Distance(DatabaseCoordinate a, DatabaseCoordinate b, double radius)
    {
        GeographyInput.Radius(radius);
        GeographyInput.Position(a);
        GeographyInput.Position(b);
        return radius * Ray.From(a).Angle(Ray.From(b));
    }

    /// <summary>
    /// Finds the minimum great-circle separation.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="radius">Finite positive sphere radius.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The distance in radius units, or null for an empty operand.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ, an edge or ring is ambiguous, or the radius is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static double? Distance(DatabaseGeography a, DatabaseGeography b, double radius,
        CancellationToken cancellationToken = default)
    {
        GeographyInput.Radius(radius);
        return SphericalRelations.Distance(a, b, radius, cancellationToken);
    }

    /// <summary>
    /// Tests the minimum distance against an inclusive threshold.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="distance">Inclusive finite nonnegative threshold in radius units.</param>
    /// <param name="radius">Finite positive sphere radius.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when both shapes are nonempty and the distance is at most the threshold.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ, an edge or ring is ambiguous, or a numeric argument is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool WithinDistance(DatabaseGeography a, DatabaseGeography b, double distance, double radius,
        CancellationToken cancellationToken = default)
    {
        GeographyInput.Threshold(distance);
        GeographyInput.Radius(radius);
        return SphericalRelations.Distance(a, b, radius, cancellationToken) <= distance;
    }

    /// <summary>
    /// Sums line lengths, excluding polygon perimeters.
    /// </summary>
    /// <param name="geography">The geographic shape.</param>
    /// <param name="radius">Finite positive sphere radius.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The length in radius units.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">An edge or ring is ambiguous or the radius is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static double Length(DatabaseGeography geography, double radius,
        CancellationToken cancellationToken = default)
    {
        GeographyInput.Radius(radius);
        return GeographyMeasure.Sum(geography, false, radius, cancellationToken);
    }

    /// <summary>
    /// Sums polygon areas less their holes, independent of winding.
    /// </summary>
    /// <param name="geography">The geographic shape.</param>
    /// <param name="radius">Finite positive sphere radius.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The area in squared radius units.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">An edge or ring is ambiguous or the radius is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static double Area(DatabaseGeography geography, double radius,
        CancellationToken cancellationToken = default)
    {
        GeographyInput.Radius(radius);
        return GeographyMeasure.Sum(geography, true, radius, cancellationToken);
    }

    /// <summary>
    /// Tests geography intersection using the PostGIS spherical tolerance of ten micrometres.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True for contact or a gap within tolerance, false for empty operands.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool Intersects(DatabaseGeography a, DatabaseGeography b,
        CancellationToken cancellationToken = default)
        => WithinDistance(a, b, 0.00001, PostGisRadius, cancellationToken);

    /// <summary>
    /// Tests the complement of geography intersection.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True for a gap beyond tolerance or an empty operand.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool Disjoint(DatabaseGeography a, DatabaseGeography b,
        CancellationToken cancellationToken = default)
        => !Intersects(a, b, cancellationToken);

    /// <summary>
    /// Tests full coverage of the first shape by the second with a shared interior point.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>False for empty shapes and boundary-only contact.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool Within(DatabaseGeography a, DatabaseGeography b,
        CancellationToken cancellationToken = default)
        => SphericalRelations.Covered(a, b, true, cancellationToken);

    /// <summary>
    /// Tests whether the second shape is within the first.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>False for empty shapes and boundary-only contact.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool Contains(DatabaseGeography a, DatabaseGeography b,
        CancellationToken cancellationToken = default)
        => Within(b, a, cancellationToken);

    /// <summary>
    /// Tests full coverage of the second shape by the first, including its boundary.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when both shapes are nonempty and no part of the second lies outside the first.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">SRIDs differ or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool Covers(DatabaseGeography a, DatabaseGeography b,
        CancellationToken cancellationToken = default)
        => SphericalRelations.Covered(b, a, false, cancellationToken);
}
