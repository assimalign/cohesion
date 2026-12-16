using System;
using System.Numerics;
using System.Threading;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

internal readonly record struct SphericalRing(Arc[] Edges, double SignedArea)
{
    internal static SphericalRing Create(Arc[] edges, CancellationToken token)
    {
        if (edges.Length < 3) { return new(edges, 0); }
        var origin = edges[0].A;
        var sum = new CompensatedSum();
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            if (origin.Dot(edge.A).Sign <= 0)
            {
                // A fan can contain an antipodal diagonal. For widely spread
                // vertices use total turning instead, with no extra diagonals.
                return new(edges, FromTurns(edges, token));
            }
            sum.Add(Triangle(origin, edge));
        }
        return new(edges, Math.IEEERemainder(sum.Value, 4 * Math.PI));
    }

    // Signed solid angle. Form the determinant exactly, even when it is tiny
    // compared with all six products in its expansion.
    private static double Triangle(Ray p, Arc edge)
    {
        BigInteger det = edge.Normal.Dot(p);
        if (det.IsZero) { return 0; }
        var a = edge.A;
        var b = edge.B;
        var pp = p.Dot(p);
        var aa = a.Dot(a);
        var bb = b.Dot(b);
        int bits = (int)((pp.GetBitLength() + aa.GetBitLength() + bb.GetBitLength()) / 2);
        double denominator = ExactGrid.Measure(pp * aa * bb, 1, -bits, true)
            + Term(p.Dot(a), bb) + Term(p.Dot(b), aa) + Term(a.Dot(b), pp);
        return 2 * Math.Atan2(Ray.Scaled(det, bits), denominator);

        double Term(BigInteger dot, BigInteger length) =>
            dot.Sign * ExactGrid.Measure(dot * dot * length, 1, -bits, true);
    }

    private static double FromTurns(Arc[] edges, CancellationToken token)
    {
        var turns = new CompensatedSum();
        var previous = edges[^1];
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            turns.Add(previous.Side(edge.B) * previous.Normal.Angle(edge.Normal));
            previous = edge;
        }
        return Math.CopySign(2 * Math.PI, turns.Value) - turns.Value;
    }

    internal Location Locate(Ray p, CancellationToken token, Ray shift = default)
    {
        // Start inside an edge, where we know which side is interior. This
        // avoids a presumed exterior pole or any restriction to one chart.
        Ray start = default;
        int initial = 0;
        foreach (var edge in Edges)
        {
            token.ThrowIfCancellationRequested();
            int side = Sign(edge.Normal, p, shift);
            if (side == 0 && Sign(edge.Normal.Cross(edge.A), p, shift) >= 0 &&
                Sign(edge.B.Cross(edge.Normal), p, shift) >= 0) { return Location.Boundary; }
            if (side != 0 && initial == 0)
            {
                start = edge.A + edge.B;
                initial = side;
            }
        }
        if (initial == 0) { return Location.Exterior; }

        bool inside = initial == Math.Sign(SignedArea);
        var normal = start.Cross(p);
        var delta = start.Cross(shift);
        foreach (var edge in Edges)
        {
            token.ThrowIfCancellationRequested();
            bool first = Sign(edge.A, normal, delta) > 0;
            bool last = Sign(edge.B, normal, delta) > 0;
            if (first == last) { continue; }

            // Half-open crossing at a vertex. Exclude the opposite intersection
            // and both ends of the ray, especially its own starting edge.
            int direction = first ? -1 : 1;
            if (edge.Side(start) == direction && Sign(edge.Normal, p, shift) == -direction) { inside = !inside; }
        }
        return inside ? Location.Interior : Location.Exterior;
    }

    private static int Sign(Ray normal, Ray p, Ray shift)
    {
        int sign = normal.Dot(p).Sign;
        return sign == 0 ? normal.Dot(shift).Sign : sign;
    }
}

internal struct CompensatedSum
{
    private double _sum;
    private double _error;

    internal readonly double Value => _sum + _error;

    internal void Add(double value)
    {
        double total = _sum + value;
        _error += Math.Abs(_sum) >= Math.Abs(value) ? (_sum - total) + value : (value - total) + _sum;
        _sum = total;
    }
}
