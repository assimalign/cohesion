using System;
using System.Threading;

using Assimalign.Cohesion.Database.Types.Spatial.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// Geodesic measurements on the WGS84 spheroid. SRID zero also selects WGS84.
/// </summary>
public static class Wgs84Geography
{
    /// <summary>
    /// Computes the shortest geodesic distance between two positions, including antipodes.
    /// </summary>
    /// <param name="a">First longitude and latitude in degrees.</param>
    /// <param name="b">Second longitude and latitude in degrees.</param>
    /// <returns>The distance in metres.</returns>
    /// <exception cref="SpatialException">A position is outside the geographic domain.</exception>
    public static double Distance(DatabaseCoordinate a, DatabaseCoordinate b)
    {
        GeographyInput.Position(a);
        GeographyInput.Position(b);
        return Geodesic.Distance(a, b);
    }

    /// <summary>
    /// Measures a spherical closest pair on the WGS84 spheroid.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The distance in metres, or null for an empty operand.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">The SRIDs are incompatible or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static double? Distance(DatabaseGeography a, DatabaseGeography b,
        CancellationToken cancellationToken = default)
        => SphericalRelations.Distance(a, b, null, cancellationToken);

    /// <summary>
    /// Tests the minimum distance against an inclusive threshold.
    /// </summary>
    /// <param name="a">The first geography.</param>
    /// <param name="b">The second geography.</param>
    /// <param name="distance">Inclusive finite nonnegative threshold in metres.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when both shapes are nonempty and the distance is at most the threshold.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">The SRIDs are incompatible, the shape is ambiguous, or the threshold is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static bool WithinDistance(DatabaseGeography a, DatabaseGeography b, double distance,
        CancellationToken cancellationToken = default)
    {
        GeographyInput.Threshold(distance);
        return SphericalRelations.Distance(a, b, null, cancellationToken) <= distance;
    }

    /// <summary>
    /// Sums line lengths, excluding polygon perimeters.
    /// </summary>
    /// <param name="geography">The geographic shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The length in metres.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">The SRID is unsupported or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static double Length(DatabaseGeography geography,
        CancellationToken cancellationToken = default)
        => GeographyMeasure.Sum(geography, false, null, cancellationToken);

    /// <summary>
    /// Sums polygon areas less their holes, independent of winding.
    /// </summary>
    /// <param name="geography">The geographic shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The area in squared metres.</returns>
    /// <exception cref="ArgumentNullException">An input is null.</exception>
    /// <exception cref="SpatialException">The SRID is unsupported or an edge or ring is ambiguous.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static double Area(DatabaseGeography geography,
        CancellationToken cancellationToken = default)
        => GeographyMeasure.Sum(geography, true, null, cancellationToken);
}
