using System.Collections.Generic;
using System.Numerics;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// Edges have distinct endpoints. Repeated consecutive coordinates disappear when
// building paths. All determinants and all intersection parameters stay exact.
internal readonly record struct Edge(Vertex A, Vertex B)
{
    internal Vertex Direction => B - A;

    internal int Orientation(Vertex p) => Direction.Cross(p - A).Sign;

    internal int Orientation(Sample p)
    {
        if (p.Denominator.IsOne && p.Shift == default) { return Orientation(p.Numerator); }
        var d = Direction;
        int sign = d.Cross(p.Numerator - A * p.Denominator).Sign;
        return sign == 0 ? d.Cross(p.Shift).Sign : sign;
    }

    internal bool Covers(Vertex p) => Orientation(p) == 0 && (p - A).Dot(p - B).Sign <= 0;

    internal bool Covers(Sample p)
    {
        if (Orientation(p) != 0) { return false; }
        var t = (p.Numerator - A * p.Denominator).Dot(Direction);
        var end = Direction.Squared * p.Denominator;
        if (t.IsZero) { return p.Shift.Dot(Direction).Sign >= 0; }
        if (t == end) { return p.Shift.Dot(Direction).Sign <= 0; }
        return t.Sign > 0 && t < end;
    }

    internal bool Intersects(Edge other)
    {
        if (BigInteger.Max(A.X, B.X) < BigInteger.Min(other.A.X, other.B.X) ||
            BigInteger.Max(other.A.X, other.B.X) < BigInteger.Min(A.X, B.X) ||
            BigInteger.Max(A.Y, B.Y) < BigInteger.Min(other.A.Y, other.B.Y) ||
            BigInteger.Max(other.A.Y, other.B.Y) < BigInteger.Min(A.Y, B.Y)) { return false; }

        return Orientation(other.A) * Orientation(other.B) <= 0 &&
            other.Orientation(A) * other.Orientation(B) <= 0;
    }

    internal Fraction SquaredDistance(Vertex p)
    {
        var d = Direction;
        var delta = p - A;
        var projection = delta.Dot(d);
        if (projection.Sign <= 0) { return new(delta.Squared, 1); }
        var length = d.Squared;
        if (projection >= length) { return new((p - B).Squared, 1); }
        var area = d.Cross(delta);
        return new(area * area, length);
    }

    // Split at isolated intersections and at both ends of collinear overlaps.
    internal void AddCuts(Edge other, List<Fraction> cuts)
    {
        if (!Intersects(other)) { return; }
        var d = Direction;
        var divisor = d.Cross(other.Direction);
        if (divisor.IsZero)
        {
            AddInterior((other.A - A).Dot(d), d.Squared, cuts);
            AddInterior((other.B - A).Dot(d), d.Squared, cuts);
        }
        else
        {
            var numerator = (other.A - A).Cross(other.Direction);
            AddInterior(numerator * divisor.Sign, BigInteger.Abs(divisor), cuts);
        }
    }

    private static void AddInterior(BigInteger top, BigInteger bottom, List<Fraction> cuts)
    {
        if (top.Sign > 0 && top < bottom) { cuts.Add(new(top, bottom)); }
    }

    internal Sample Between(Fraction from, Fraction to)
    {
        // The mediant lies strictly inside the interval and avoids a denominator product.
        var denominator = from.Bottom + to.Bottom;
        return new(A * denominator + Direction * (from.Top + to.Top), denominator);
    }
}
