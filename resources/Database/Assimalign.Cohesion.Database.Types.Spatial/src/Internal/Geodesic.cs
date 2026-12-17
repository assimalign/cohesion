using System;
using System.Threading;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Internal;

// Auxiliary sphere integrals, equations 7 and 8 of https://arxiv.org/abs/1109.4448.
// Solve for longitude on that sphere, integrating the small corrections directly.
internal static class Geodesic
{
    internal const double Major = 6378137;
    internal const double Flattening = 1 / 298.257223563;
    private const double ratio = 1 - Flattening;
    private const double e2 = Flattening * (2 - Flattening);
    // The longitude correction is at most pi * e² / (1 + b/a) = pi * f.
    private const double maxCorrection = Math.PI * Flattening;
    private const double radians = Math.PI / 180;
    private static readonly double _pole = (1 + ratio * ratio * Math.Atanh(Math.Sqrt(e2)) / Math.Sqrt(e2)) / 2;

    // Positive abscissas and weights for 16-point Gauss-Legendre quadrature.
    private static ReadOnlySpan<double> Nodes => [
        0.09501250983763744, 0.2816035507792589, 0.4580167776572274, 0.6178762444026438,
        0.7554044083550030, 0.8656312023878318, 0.9445750230732326, 0.9894009349916499];
    private static ReadOnlySpan<double> Weights => [
        0.1894506104550685, 0.1826034150449236, 0.16915651939500254, 0.14959598881657673,
        0.12462897125553387, 0.09515851168249278, 0.06225352393864789, 0.027152459411754095];

    private readonly record struct Latitude(double Sin, double Cos, double Scale)
    {
        internal static Latitude From(double degrees)
        {
            var (s, c) = SinCos(degrees);
            double h = double.Hypot(ratio * s, c);
            return new(ratio * s / h, c / h, h);
        }
    }

    private static (double Sin, double Cos) SinCos(double degrees)
    {
        double quarterTurns = Math.Round(degrees / 90);
        var (s, c) = Math.SinCos((degrees - 90 * quarterTurns) * radians);
        return ((int)quarterTurns & 3) switch { 0 => (s, c), 1 => (c, -s), 2 => (-s, -c), _ => (-c, s) };
    }

    private static double Longitude(double from, double to)
    {
        double delta = to - from;
        if (delta > 180) { return (to - 180) - (from + 180); }
        if (delta < -180) { return (to + 180) - (from - 180); }
        return delta;
    }

    internal static double Distance(DatabaseCoordinate a, DatabaseCoordinate b) =>
        Solve(a.Y, b.Y, Math.Abs(Longitude(a.X, b.X))).Distance;

    internal static double Distance(Ray a, Ray b, double angle)
    {
        if (angle == 0) { return 0; }
        if (angle >= 1e-9) { return Distance(a.Coordinates(), b.Coordinates()); }

        // A projected witness can round onto the source in longitude/latitude.
        // For sub-centimetre gaps use the local WGS84 metric directly on the
        // exact tangent. Average both ends for symmetry.
        var normal = a.Cross(b);
        double normalZ2 = ExactGrid.Measure(normal.Z * normal.Z, normal.Dot(normal), 0, false);
        return angle * ((Scale(a) + Scale(b)) / 2);

        double Scale(Ray p)
        {
            var horizontal = p.X * p.X + p.Y * p.Y;
            double cos2 = ExactGrid.Measure(horizontal, p.Dot(p), 0, false);
            double d = 1 - e2 * (1 - cos2);
            double primeVertical = Major / Math.Sqrt(d);
            double meridian = primeVertical * (1 - e2) / d;
            // The normal's vertical component is cos(latitude) sin(azimuth).
            double east2 = cos2 > 0 ? Math.Min(1, normalZ2 / cos2) : 0;
            return Math.Sqrt(east2 * primeVertical * primeVertical + (1 - east2) * meridian * meridian);
        }
    }

    internal static double Area(ReadOnlySpan<DatabaseCoordinate> ring, CancellationToken token)
    {
        // Sum strips to the equator. An odd longitude winding leaves a
        // hemisphere between the strips and the pole enclosed by the ring.
        var strips = new CompensatedSum();
        int turns = 0;
        for (int i = 1; i < ring.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = ring[i - 1];
            var b = ring[i];
            double x = CanonicalLongitude(a), y = CanonicalLongitude(b);
            double longitude = Longitude(x, y);
            if (longitude == 0) { continue; }
            if (y - x > 180) { turns--; }
            if (y - x < -180) { turns++; }
            strips.Add(Math.Sign(longitude) * Solve(a.Y, b.Y, Math.Abs(longitude)).Strip);
        }
        double half = 2 * Math.PI * _pole;
        double area = Math.IEEERemainder(strips.Value - (turns % 2) * half, 2 * half);
        return Math.Abs(area) * Major * Major;

        static double CanonicalLongitude(DatabaseCoordinate p) =>
            Math.Abs(p.Y) == 90 ? 0 : p.X == -180 ? 180 : p.X;
    }

    // On the auxiliary sphere z(u) = sin(beta1) cos(u) + north sin(u),
    // where u measures arc from the first point. East is sin(alpha0).
    private readonly record struct Path(double Arc, double Start, double North, double East, double Excess)
    {
        internal double Distance => Major * (Arc - Integrate(Integral.Distance));
        internal double Correction => East * Integrate(Integral.Longitude);
        internal double Strip => _pole * Excess + East * Integrate(Integral.Area);

        private double Integrate(Integral kind)
        {
            double half = Arc / 2;
            var (s, c) = Math.SinCos(half);
            double middle = Start * c + North * s;
            double slope = North * c - Start * s;
            double sum = 0;
            for (int i = 0; i < Nodes.Length; i++)
            {
                var (sin, cos) = Math.SinCos(half * Nodes[i]);
                double z = middle * cos, step = slope * sin;
                sum += Weights[i] * (Value(z - step, kind) + Value(z + step, kind));
            }
            return half * sum;
        }
    }

    private enum Integral { Longitude, Distance, Area }

    private static double Value(double z, Integral kind)
    {
        double horizontal = 1 - z * z;
        double d2 = 1 - e2 * horizontal;
        if (kind != Integral.Area)
        {
            double correction = e2 / (1 + Math.Sqrt(d2));
            return kind == Integral.Distance ? horizontal * correction : correction;
        }

        // Remove the polar singularity analytically. Subtract the equal-area
        // sphere strip before dividing by 1 - z^2, using the atanh power series
        // and (1 - t^j)/(1 - t) = 1 + ... + t^(j-1).
        double t = z * z / d2;
        double polynomial = 0, geometric = 1, power = 1;
        for (int j = 1; j <= 8; j++)
        {
            polynomial += power * geometric / (2 * j + 1);
            geometric = 1 + t * geometric;
            power *= e2;
        }
        return -z * e2 / 2 * (1 + (1 - e2) * (1 - e2) * polynomial / d2);
    }

    private static Path Solve(double lat1, double lat2, double longitude)
    {
        var a = Latitude.From(lat1);
        var b = Latitude.From(lat2);
        double lambda = longitude * radians;
        if (longitude == 0 || a.Cos == 0 || b.Cos == 0)
        {
            if (lat1 == lat2) { return default; }
            double angle = Math.Atan2(ratio * Math.Abs(SinCos(lat2 - lat1).Sin) / (a.Scale * b.Scale),
                a.Sin * b.Sin + a.Cos * b.Cos);
            double pole = a.Cos == 0 ? a.Sin : b.Sin;
            return new(angle, a.Sin, Math.CopySign(a.Cos, lat2 - lat1), 0, pole * lambda);
        }

        // Use the supplement near pi. The root can be orders of magnitude
        // closer to pi than the input, especially at opposite latitudes.
        bool supplement = longitude > 90;
        double target = supplement ? (180 - longitude) * radians : lambda;
        double difference = ratio * SinCos(supplement ? lat2 + lat1 : lat2 - lat1).Sin / (a.Scale * b.Scale);
        if (supplement && lat1 == -lat2 && target <= maxCorrection)
        {
            // At omega = pi a whole family of half circles has the same
            // endpoints. Solve instead for the conserved east component.
            var limit = new Path(Math.PI, a.Sin, 0, a.Cos, 0);
            if (target <= limit.Correction)
            {
                if (target == 0) { return limit with { North = a.Cos, East = 0, Excess = Math.PI }; }
                double low = 0, high = a.Cos;
                Path halfCircle = limit;
                for (int i = 0; i < 64; i++)
                {
                    double east = (low + high) / 2;
                    double north = Math.Sqrt((a.Cos - east) * (a.Cos + east));
                    halfCircle = new Path(Math.PI, a.Sin, north, east, 2 * Math.Atan2(north, east));
                    if (east == low || east == high) { break; }
                    if (halfCircle.Correction < target) { low = east; }
                    else { high = east; }
                }
                return halfCircle;
            }
        }

        // Away from the cut locus the longitude correction is a contraction.
        // Keep a sign bracket as well, switching to bisection near the cut.
        double left = supplement ? 0 : target;
        double right = supplement ? target : target + maxCorrection;
        double trial = target;
        Path path = default;
        // A root arbitrarily close to zero can require the full exponent
        // range of a double. Ordinarily consecutive trials coincide much sooner.
        for (int i = 0; i < 1152; i++)
        {
            var (s, c) = Math.SinCos(trial / 2);
            double x = difference + (supplement ? -2 : 2) * a.Sin * b.Cos * s * s;
            double y = 2 * b.Cos * s * c;
            double norm = double.Hypot(x, y);
            if (norm == 0)
            {
                // Underflow in the angular difference. The two limiting
                // cases are coincidence and the antipodal meridian.
                return supplement ? new(Math.PI, a.Sin, a.Cos, 0, Math.PI) : default;
            }
            double dot = a.Sin * b.Sin + (supplement ? -1 : 1) * a.Cos * b.Cos * (c * c - s * s);
            path = new(Math.Atan2(norm, dot), a.Sin, a.Cos * (x / norm), a.Cos * (y / norm), 0);
            double next = target + (supplement ? -path.Correction : path.Correction);
            if (trial == next) { break; }
            if (trial > next) { right = trial; }
            else { left = trial; }
            if (i >= 10 || next <= left || next >= right) { next = (left + right) / 2; }
            if (trial == next) { break; }
            trial = next;
        }

        // Spherical excess of the quadrilateral to the equator. Half angles
        // keep this well conditioned for short edges and near the date line.
        var (sin, cos) = Math.SinCos(trial / 2);
        double sum = Math.Sign(lat1) != Math.Sign(lat2)
            ? ratio * SinCos(lat1 + lat2).Sin / (a.Scale * b.Scale)
            : a.Sin * b.Cos + b.Sin * a.Cos;
        double excess = 2 * Math.Atan2(sum * (supplement ? cos : sin),
            (a.Cos + b.Cos) * (supplement ? sin : cos));
        return path with { Excess = excess };
    }
}
