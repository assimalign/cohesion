using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// A point on the closed minor arc is a positive linear combination of the
// endpoints. The two inward tangent planes test its coefficients.
internal readonly record struct Arc(Ray A, Ray B)
{
    internal Ray Normal { get; } = A.Cross(B);

    internal int Side(Ray p) => Normal.Dot(p).Sign;

    internal bool Between(Ray p) => Normal.Cross(A).Dot(p).Sign >= 0 && B.Cross(Normal).Dot(p).Sign >= 0;

    internal bool Covers(Ray p) => Side(p) == 0 && Between(p);

    internal bool Intersects(Arc other)
    {
        int c = Side(other.A), d = Side(other.B);
        if (c * d > 0) { return false; }
        int a = other.Side(A), b = other.Side(B);
        // The great circles meet twice. Both straddles must select the
        // same antipode, which requires opposite signs at the two starts.
        if (c * d < 0 && a * b < 0) { return a == -c; }
        return c == 0 && Between(other.A) || d == 0 && Between(other.B) ||
            a == 0 && other.Between(A) || b == 0 && other.Between(B);
    }

    internal void Cut(Arc other, List<Ray> cuts)
    {
        if (!Intersects(other)) { return; }
        int side = Side(other.A);
        if (side * Side(other.B) < 0)
        {
            Ray p = Normal.Cross(other.Normal);
            cuts.Add(side < 0 ? p : -p);
        }
        else
        {
            if (Covers(other.A)) { cuts.Add(other.A); }
            if (Covers(other.B)) { cuts.Add(other.B); }
        }
    }

    internal Ray Nearest(Ray p)
    {
        if (Between(p))
        {
            Ray projection = Normal.Cross(p.Cross(Normal));
            if (projection != default) { return projection; }
        }
        return p.Angle(A) <= p.Angle(B) ? A : B;
    }
}
