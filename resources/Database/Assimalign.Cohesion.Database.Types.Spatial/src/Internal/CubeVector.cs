using System;
using System.Numerics;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// Cube coordinates are signed, with the face planes at +/-Scale. The six
// frames meet end-to-start along the curve. Local Z points out of the face.
internal readonly record struct CubeVector(long X, long Y, long Z)
{
    internal const long Scale = 1L << 44;

    internal static CubeVector World(int face, long u, long v, long w) => face switch
    {
        0 => new(w, u, v),
        1 => new(-v, w, u),
        2 => new(-u, -v, w),
        3 => new(-w, -u, -v),
        4 => new(v, -w, -u),
        _ => new(u, v, -w)
    };

    internal CubeVector Local(int face) => face switch
    {
        0 => new(Y, Z, X),
        1 => new(Z, -X, Y),
        2 => new(-X, -Y, Z),
        3 => new(-Y, -Z, -X),
        4 => new(-Z, X, -Y),
        _ => new(X, Y, -Z)
    };

    internal static CubeVector Project(Ray p)
    {
        var divisor = BigInteger.Max(BigInteger.Abs(p.X), BigInteger.Max(BigInteger.Abs(p.Y), BigInteger.Abs(p.Z)));
        return new(ProjectAxis(p.X), ProjectAxis(p.Y), ProjectAxis(p.Z));

        // Represent an open interval between even integers by its midpoint.
        // Every possible cell boundary is even. This preserves all comparisons
        // to them, including exact ties, with at most one unit of error.
        long ProjectAxis(BigInteger component)
        {
            var half = BigInteger.DivRem(BigInteger.Abs(component) * (Scale / 2), divisor, out var remainder);
            return component.Sign * (2 * (long)half + (remainder.IsZero ? 0 : 1));
        }
    }

    internal CellGrid Cell(int level)
    {
        int face = 0;
        while (Local(face).Z != Scale) { face++; }
        var p = Local(face);
        int shift = SpatialCell.MaxLevel - level;
        return new(face, Leaf(p.X) >> shift, Leaf(p.Y) >> shift, level);
    }

    internal static int Leaf(long value) =>
        (int)Math.Clamp((value + Scale) / (2 * Scale / CellGrid.Size), 0, CellGrid.Size - 1);

    internal static CubeVector Low(CubeVector a, CubeVector b) =>
        new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));

    internal static CubeVector High(CubeVector a, CubeVector b) =>
        new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
}
