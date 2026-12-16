using System;
using System.Collections.Generic;
using System.Numerics;

namespace Assimalign.Cohesion.Database.Types.Internal;

// RFC 7946 prescribes the winding on the wire. A foreign member records only
// the reversals needed to recover the original ordered value. Number rings
// across one Polygon or MultiPolygon in coordinate order, starting at zero.
internal static class GeoJsonRings
{
    internal static DatabaseGeometry Orient(DatabaseGeometry shape, List<int> reversals, bool restore)
    {
        int index = 0, next = 0;
        DatabaseGeometry result;
        if (shape.Kind == DatabaseGeometryKind.Polygon)
        {
            result = Polygon(shape);
        }
        else
        {
            DatabaseGeometry[]? polygons = null;
            for (int i = 0; i < shape.Parts.Length; i++)
            {
                var child = Polygon(shape.Parts[i]);
                if (ReferenceEquals(child, shape.Parts[i])) { continue; }
                polygons ??= shape.Parts.ToArray();
                polygons[i] = child;
            }
            result = polygons is null ? shape : new(shape.Kind, [], polygons, shape.Srid);
        }
        if (restore && next != reversals.Count) { throw new DatabaseTypeException(ErrorMessages.SpatialInvalid); }
        return result;

        DatabaseGeometry Polygon(DatabaseGeometry polygon)
        {
            DatabaseGeometry[]? rings = null;
            for (int i = 0; i < polygon.Parts.Length; i++, index++)
            {
                var ring = polygon.Parts[i];
                if (restore)
                {
                    if (next == reversals.Count || reversals[next] != index) { continue; }
                    next++;
                }
                else
                {
                    int winding = Winding(ring.Coordinates);
                    if (i == 0 ? winding >= 0 : winding <= 0) { continue; }
                    reversals.Add(index);
                }
                rings ??= polygon.Parts.ToArray();
                var reversed = ring.Coordinates.ToArray();
                Array.Reverse(reversed);
                rings[i] = new(ring.Kind, reversed, [], ring.Srid);
            }
            return rings is null ? polygon : new(polygon.Kind, [], rings, polygon.Srid);
        }
    }

    // At a lexicographic minimum a simple ring makes a convex turn. Ignore
    // duplicate neighbours, including the repeated closing coordinate. Only
    // three vertices need exact conversion, even for a very long ring.
    private static int Winding(ReadOnlySpan<DatabaseCoordinate> path)
    {
        int end = path.Length - 1, min = 0;
        for (int i = 1; i < end; i++)
        {
            if (path[i].X < path[min].X || path[i].X == path[min].X && path[i].Y < path[min].Y) { min = i; }
        }
        var p = path[min];
        int previous = min == 0 ? end - 1 : min - 1;
        while (previous > 0 && path[previous] == p) { previous--; }
        int next = min + 1;
        while (next < end && path[next] == p) { next++; }
        var a = path[previous];
        var b = path[next];
        var x = Integer(p.X);
        var y = Integer(p.Y);
        return ((x - Integer(a.X)) * (Integer(b.Y) - y) - (y - Integer(a.Y)) * (Integer(b.X) - x)).Sign;

        // Scale all binary64 values by the same power of two, including subnormals.
        static BigInteger Integer(double value)
        {
            if (value == 0) { return BigInteger.Zero; }
            int exponent = Math.ILogB(value);
            return (BigInteger)(long)Math.ScaleB(value, 52 - exponent) << (exponent + 1074);
        }
    }
}
