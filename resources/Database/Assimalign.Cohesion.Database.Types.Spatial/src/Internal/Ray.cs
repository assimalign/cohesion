using System;
using System.Globalization;
using System.Numerics;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// A direction in homogeneous coordinates. Positive scaling changes no sign.
// All cross products, including intersections and interval samples, stay integral.
internal readonly record struct Ray(BigInteger X, BigInteger Y, BigInteger Z)
{
    private static readonly BigInteger _pi = BigInteger.Parse("3243f6a8885a308d313198a2e03707344a4093822",
        NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    internal static Ray From(DatabaseCoordinate p)
    {
        if (Math.Abs(p.Y) == 90) { return new(0, 0, Math.Sign(p.Y)); }
        var (sin, cos, unit) = SinCos(p.X);
        var (north, horizontal, _) = SinCos(p.Y);
        return new(horizontal * cos, horizontal * sin, north * unit);
    }

    // Reduce in degrees before converting. Opposite longitudes therefore
    // generate opposite horizontal rays, and all points of a meridian are
    // exactly coplanar. Give very small angles extra fractional places.
    private static (BigInteger Sin, BigInteger Cos, BigInteger Unit) SinCos(double degrees)
    {
        int quadrant = (int)Math.Round(degrees / 90);
        double remainder = degrees - 90 * quadrant;
        int bits = remainder == 0 ? 128 : 128 + Math.Max(0, -Math.ILogB(remainder));
        BigInteger one = BigInteger.One << bits;
        BigInteger angle = (new ExactGrid(-bits).Integer(Math.Abs(remainder)) * _pi / 180) >> 160;
        BigInteger squared = (angle * angle) >> bits;
        BigInteger sine = angle, cosine = one;
        BigInteger odd = angle, even = one;
        for (int i = 2; i <= 40 && !even.IsZero; i += 2)
        {
            even = -((even * squared) >> bits) / (i * (i - 1));
            odd = -((odd * squared) >> bits) / (i * (i + 1));
            cosine += even;
            sine += odd;
        }
        if (remainder < 0) { sine = -sine; }
        return (quadrant & 3) switch
        {
            0 => (sine, cosine, one),
            1 => (cosine, -sine, one),
            2 => (-sine, -cosine, one),
            _ => (-cosine, sine, one)
        };
    }

    public static Ray operator +(Ray a, Ray b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Ray operator -(Ray a) => new(-a.X, -a.Y, -a.Z);
    internal BigInteger Dot(Ray b) => X * b.X + Y * b.Y + Z * b.Z;
    internal Ray Cross(Ray b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    internal int Side(Ray b, Ray p) => Cross(b).Dot(p).Sign;
    internal bool Same(Ray b) => this == b || Dot(b).Sign > 0 && Cross(b) == default;

    internal double Angle(Ray b)
    {
        var cross = Cross(b);
        return Atan2(cross.Dot(cross), Dot(b));
    }

    // atan2(sqrt(y2), x) with a common exponent removed before conversion.
    internal static double Atan2(BigInteger y2, BigInteger x)
    {
        int scale = (int)Math.Max(y2.GetBitLength() / 2, x.GetBitLength());
        double y = ExactGrid.Measure(y2, 1, -scale, true);
        return Math.Atan2(y, Scaled(x, scale));
    }

    internal static double Scaled(BigInteger n, int bits) =>
        n.Sign * ExactGrid.Measure(BigInteger.Abs(n), 1, -bits, false);

    internal DatabaseCoordinate Coordinates()
    {
        int scale = (int)Math.Max(X.GetBitLength(), Y.GetBitLength());
        double longitude = Math.Atan2(Scaled(Y, scale), Scaled(X, scale));
        int bits = (int)Math.Max(scale, Z.GetBitLength());
        double latitude = Math.Atan2(Scaled(Z, bits), ExactGrid.Measure(X * X + Y * Y, 1, -bits, true));
        return new(longitude * (180 / Math.PI), latitude * (180 / Math.PI));
    }
}
