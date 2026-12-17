using System;
using System.Numerics;
using System.Threading;

using Assimalign.Cohesion.Database.Types.Spatial.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// Cartesian measurements and exact topological predicates on two-dimensional geometries.
/// Binary operations require matching SRIDs. Use IsValid before querying untrusted shapes.
/// </summary>
public static class PlanarGeometry
{
    /// <summary>
    /// Checks the simple features validity conditions, including polygon topology.
    /// </summary>
    /// <param name="geometry">The planar shape.</param>
    /// <param name="reason">The first failed condition, or Valid.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>True for valid shapes, including empty shapes.</returns>
    public static bool IsValid(DatabaseGeometry geometry, out SpatialValidity reason, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        reason = Validity.Check(geometry, ExactGrid.For(geometry, cancellationToken), cancellationToken);
        return reason == SpatialValidity.Valid;
    }

    /// <summary>
    /// Finds the smallest axis-aligned rectangle containing the geometry.
    /// </summary>
    /// <param name="geometry">The planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>The minimum and maximum corners, or null for an empty shape.</returns>
    public static (DatabaseCoordinate Min, DatabaseCoordinate Max)? Envelope(DatabaseGeometry geometry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        double left = double.PositiveInfinity, bottom = double.PositiveInfinity;
        double right = double.NegativeInfinity, top = double.NegativeInfinity;
        Visit(geometry);
        return geometry.IsEmpty ? null : (new(left, bottom), new(right, top));

        void Visit(DatabaseGeometry shape)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var point in shape.Coordinates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                left = Math.Min(left, point.X);
                bottom = Math.Min(bottom, point.Y);
                right = Math.Max(right, point.X);
                top = Math.Max(top, point.Y);
            }
            foreach (var child in shape.Parts) { Visit(child); }
        }
    }

    /// <summary>
    /// Computes the arithmetic mean of a point or multipoint, counting duplicate members.
    /// </summary>
    /// <param name="geometry">The planar point set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The mean position, or null for an empty value or a different geometry kind.</returns>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public static DatabaseCoordinate? PointCentroid(DatabaseGeometry geometry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        cancellationToken.ThrowIfCancellationRequested();
        if (geometry.IsEmpty) { return null; }
        if (geometry.Kind == DatabaseGeometryKind.Point) { return geometry.Coordinates[0]; }
        if (geometry.Kind != DatabaseGeometryKind.MultiPoint) { return null; }

        var grid = ExactGrid.For(geometry, cancellationToken);
        Vertex sum = default;
        int count = 0;
        foreach (var point in geometry.Parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (point.IsEmpty) { continue; }
            sum += grid.Convert(point.Coordinates[0]);
            count++;
        }
        return new(Mean(sum.X), Mean(sum.Y));

        double Mean(BigInteger value) => value.Sign * ExactGrid.Measure(BigInteger.Abs(value), count, grid.Exponent, false);
    }

    /// <summary>
    /// Sums polygon areas, subtracting interior rings regardless of orientation.
    /// </summary>
    /// <param name="geometry">The planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>The area in squared coordinate units, zero for a shape without polygons.</returns>
    public static double Area(DatabaseGeometry geometry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var grid = ExactGrid.For(geometry, cancellationToken);
        BigInteger twiceArea = 0;
        Visit(geometry);
        return ExactGrid.Measure(twiceArea, 1, 2 * grid.Exponent - 1, false);

        void Visit(DatabaseGeometry shape)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (shape.Kind != DatabaseGeometryKind.Polygon)
            {
                foreach (var child in shape.Parts) { Visit(child); }
                return;
            }
            for (int r = 0; r < shape.Parts.Length; r++)
            {
                var ring = shape.Parts[r].Coordinates;
                if (ring.IsEmpty) { continue; }
                BigInteger sum = 0;
                var last = grid.Convert(ring[^1]);
                foreach (var coordinate in ring)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var current = grid.Convert(coordinate);
                    sum += last.Cross(current);
                    last = current;
                }
                twiceArea += r == 0 ? BigInteger.Abs(sum) : -BigInteger.Abs(sum);
            }
        }
    }

    /// <summary>
    /// Sums the lengths of line strings. Polygon perimeters are excluded.
    /// </summary>
    /// <param name="geometry">The planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">The shape is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>The length in coordinate units, zero for a shape without lines.</returns>
    public static double Length(DatabaseGeometry geometry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        double total = 0;
        Visit(geometry);
        return total;

        void Visit(DatabaseGeometry shape)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (shape.Kind == DatabaseGeometryKind.Polygon) { return; }
            var path = shape.Coordinates;
            for (int i = 1; i < path.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                total += double.Hypot(path[i].X - path[i - 1].X, path[i].Y - path[i - 1].Y);
            }
            foreach (var child in shape.Parts) { Visit(child); }
        }
    }

    /// <summary>
    /// Computes the minimum Euclidean distance between the two point sets.
    /// </summary>
    /// <param name="a">The first planar shape.</param>
    /// <param name="b">The second planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">An operand is null.</exception>
    /// <exception cref="SpatialException">The operands have different SRIDs.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>The distance in coordinate units, or null if either operand is empty.</returns>
    public static double? Distance(DatabaseGeometry a, DatabaseGeometry b, CancellationToken cancellationToken = default)
    {
        if (!Comparable(a, b, cancellationToken)) { return null; }
        var grid = ExactGrid.For(a, cancellationToken, b);
        var squared = Relations.Minimum(new(a, grid, cancellationToken), new(b, grid, cancellationToken), null);
        return ExactGrid.Measure(squared.Top, squared.Bottom, grid.Exponent, true);
    }

    /// <summary>
    /// Tests whether two geometries share any point, including their boundaries.
    /// </summary>
    /// <param name="a">The first planar shape.</param>
    /// <param name="b">The second planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">An operand is null.</exception>
    /// <exception cref="SpatialException">The operands have different SRIDs.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>True for a nonempty intersection.</returns>
    public static bool Intersects(DatabaseGeometry a, DatabaseGeometry b, CancellationToken cancellationToken = default)
        => WithinDistance(a, b, 0, cancellationToken);

    /// <summary>
    /// Tests whether the two point sets have no point in common.
    /// </summary>
    /// <param name="a">The first planar shape.</param>
    /// <param name="b">The second planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">An operand is null.</exception>
    /// <exception cref="SpatialException">The operands have different SRIDs.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>True for an empty intersection.</returns>
    public static bool Disjoint(DatabaseGeometry a, DatabaseGeometry b, CancellationToken cancellationToken = default)
        => !Intersects(a, b, cancellationToken);

    /// <summary>
    /// Tests whether the first geometry lies entirely in the second and their interiors intersect.
    /// </summary>
    /// <param name="a">The first planar shape.</param>
    /// <param name="b">The second planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">An operand is null.</exception>
    /// <exception cref="SpatialException">The operands have different SRIDs.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>False for empty operands and for boundary-only contact.</returns>
    public static bool Within(DatabaseGeometry a, DatabaseGeometry b, CancellationToken cancellationToken = default)
    {
        if (!Comparable(a, b, cancellationToken)) { return false; }
        var grid = ExactGrid.For(a, cancellationToken, b);
        return Relations.Within(new(a, grid, cancellationToken), new(b, grid, cancellationToken));
    }

    /// <summary>
    /// Tests whether the second geometry is within the first.
    /// </summary>
    /// <param name="a">The first planar shape.</param>
    /// <param name="b">The second planar shape.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">An operand is null.</exception>
    /// <exception cref="SpatialException">The operands have different SRIDs.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>False for empty operands and for boundary-only contact.</returns>
    public static bool Contains(DatabaseGeometry a, DatabaseGeometry b, CancellationToken cancellationToken = default)
        => Within(b, a, cancellationToken);

    /// <summary>
    /// Compares the exact squared distance with the squared threshold.
    /// </summary>
    /// <param name="a">The first planar shape.</param>
    /// <param name="b">The second planar shape.</param>
    /// <param name="distance">The inclusive finite nonnegative distance in coordinate units.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <exception cref="ArgumentNullException">An operand is null.</exception>
    /// <exception cref="SpatialException">The operands have different SRIDs or the threshold is invalid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <returns>True when neither operand is empty and the distance is at most the threshold.</returns>
    public static bool WithinDistance(DatabaseGeometry a, DatabaseGeometry b, double distance, CancellationToken cancellationToken = default)
    {
        bool nonempty = Comparable(a, b, cancellationToken);
        if (!double.IsFinite(distance) || distance < 0)
        {
            throw new SpatialException(SpatialErrorCode.InvalidDistance, ErrorMessages.InvalidDistance);
        }
        if (!nonempty) { return false; }
        var grid = ExactGrid.For(a, cancellationToken, b, distance);
        var radius = grid.Integer(distance);
        var limit = radius * radius;
        var squared = Relations.Minimum(new(a, grid, cancellationToken), new(b, grid, cancellationToken), limit);
        return !squared.Bottom.IsZero && squared.Top <= limit * squared.Bottom;
    }

    private static bool Comparable(DatabaseGeometry a, DatabaseGeometry b, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        token.ThrowIfCancellationRequested();
        if (a.Srid != b.Srid) { throw new SpatialException(SpatialErrorCode.MixedSrid, ErrorMessages.MixedSrid); }
        return !a.IsEmpty && !b.IsEmpty;
    }
}
