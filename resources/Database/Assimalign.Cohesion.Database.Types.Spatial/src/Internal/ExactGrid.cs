using System;
using System.Numerics;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// Every finite binary64 is an integer times a power of two. Use the coarsest common
// unit (at most one) so ordinary integer coordinates stay small even in long paths.
internal readonly record struct ExactGrid(int Exponent)
{
    internal static ExactGrid For(DatabaseGeometry a, CancellationToken token, DatabaseGeometry? b = null, double radius = 0)
    {
        int exponent = Math.Min(0, Unit(radius));
        Scan(a);
        if (b is not null) { Scan(b); }
        return new(exponent);

        void Scan(DatabaseGeometry geometry)
        {
            token.ThrowIfCancellationRequested();
            foreach (var point in geometry.Coordinates)
            {
                token.ThrowIfCancellationRequested();
                exponent = Math.Min(exponent, Math.Min(Unit(point.X), Unit(point.Y)));
            }
            foreach (var child in geometry.Parts) { Scan(child); }
        }
    }

    internal static int Unit(double value)
    {
        if (value == 0) { return 0; }
        var (significand, power) = Split(value);
        return power + BitOperations.TrailingZeroCount(significand);
    }

    private static (ulong Significand, int Power) Split(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        int encoded = (int)(bits >> 52) & 2047;
        ulong mantissa = bits & ((1UL << 52) - 1);
        return encoded == 0 ? (mantissa, -1074) : (mantissa | (1UL << 52), encoded - 1075);
    }

    internal BigInteger Integer(double value)
    {
        if (value == 0) { return BigInteger.Zero; }
        var (significand, power) = Split(value);
        int shift = power - Exponent;
        BigInteger magnitude = shift < 0 ? significand >> -shift : (BigInteger)significand << shift;
        return value < 0 ? -magnitude : magnitude;
    }

    internal Vertex Convert(DatabaseCoordinate p) => new(Integer(p.X), Integer(p.Y));

    // Reduce operands before converting to double so neither the numerator nor
    // denominator can overflow before the final scale is applied.
    internal static double Measure(BigInteger numerator, BigInteger denominator, int exponent, bool squareRoot)
    {
        if (numerator.IsZero) { return 0; }
        int top = Math.Max(0, (int)numerator.GetBitLength() - 62);
        int bottom = Math.Max(0, (int)denominator.GetBitLength() - 62);
        double ratio = (double)(numerator >> top) / (double)(denominator >> bottom);
        int shift = top - bottom;
        if (squareRoot)
        {
            ratio = Math.Sqrt(ratio * ((shift & 1) == 0 ? 1 : 2));
            shift >>= 1;
        }
        return Math.ScaleB(ratio, exponent + shift);
    }
}

internal readonly record struct Vertex(BigInteger X, BigInteger Y)
{
    public static Vertex operator +(Vertex a, Vertex b) => new(a.X + b.X, a.Y + b.Y);
    public static Vertex operator -(Vertex a, Vertex b) => new(a.X - b.X, a.Y - b.Y);
    public static Vertex operator *(Vertex a, BigInteger factor) => new(a.X * factor, a.Y * factor);

    internal BigInteger Dot(Vertex b) => X * b.X + Y * b.Y;
    internal BigInteger Cross(Vertex b) => X * b.Y - Y * b.X;
    internal BigInteger Squared => Dot(this);
}

internal readonly record struct Fraction(BigInteger Top, BigInteger Bottom) : IComparable<Fraction>
{
    internal static Fraction Zero => new(0, 1);
    internal static Fraction One => new(1, 1);

    public int CompareTo(Fraction other) => (Top * other.Bottom).CompareTo(other.Top * Bottom);
}

// A rational point and an optional infinitesimal displacement. Only the sign of
// linear expressions is needed. Ties are resolved by their directional derivative.
internal readonly record struct Sample(Vertex Numerator, BigInteger Denominator, Vertex Shift = default)
{
    internal static Sample At(Vertex p) => new(p, 1);

    internal int CompareY(Vertex p)
    {
        int sign = (Numerator.Y - p.Y * Denominator).Sign;
        return sign == 0 ? Shift.Y.Sign : sign;
    }

    internal bool EqualsPoint(Vertex p) => Shift == default && Numerator == p * Denominator;
}
