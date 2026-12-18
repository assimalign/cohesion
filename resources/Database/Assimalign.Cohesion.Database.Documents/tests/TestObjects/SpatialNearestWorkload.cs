using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Documents.Tests;

internal static class SpatialNearestWorkload
{
    internal static readonly (double X, double Y)[] Sites =
    [
        (-122.42, 37.77), (2.35, 48.86), (36.82, -1.29), (151.21, -33.87),
        (180, 15), (180, -45), (0, 90), (0, -90)
    ];

    internal static string Point(bool geo, (double X, double Y) center)
    {
        string pair = Position(center);
        return geo ? Geometry("Point", pair) : pair;
    }

    // Use the same centers for planar points and spherical shapes. The first
    // six classes split evenly between scattered and clustered centers.
    internal static IEnumerable<(string Id, byte[] Content)> Documents(bool geo)
    {
        var random = new Random(1642);
        double Bearing() => random.NextDouble() * 2 * Math.PI;
        for (int kind = 0; kind < 8; kind++)
        {
            for (int i = 0; i < 256; i++)
            {
                (double X, double Y) center = kind switch
                {
                    6 => (180, random.NextDouble() * 150 - 75),
                    7 => Sites[6 + i % 2],
                    _ when i < 128 => (random.NextDouble() * 360 - 180, random.NextDouble() * 150 - 75),
                    _ => Move(Sites[i % 4], Bearing(), Math.Pow(10, 1 + 5 * random.NextDouble()))
                };
                double size = kind switch
                {
                    0 => 0, 1 => 100, 2 => 10_000, 3 => 1_000_000, 4 => 1_000, 5 => 2_000_000,
                    _ => Math.Pow(10, 3 + 3 * random.NextDouble())
                };
                if (kind is > 0 and < 6) { size *= 0.8 + 0.4 * random.NextDouble(); }
                double bearing = Bearing();
                string value = geo ? Shape(center, size, bearing, kind is 4 or 5) : Position(center);
                yield return ((256 * kind + i).ToString("D4", CultureInfo.InvariantCulture),
                    Encoding.UTF8.GetBytes("{\"p\":" + value + "}"));
            }
        }
    }

    private static string Position((double X, double Y) point) =>
        FormattableString.Invariant($"[{point.X:R},{point.Y:R}]");

    private static string Geometry(string kind, string coordinates) =>
        "{\"type\":\"" + kind + "\",\"coordinates\":" + coordinates + "}";

    private static string Shape((double X, double Y) center, double size, double bearing, bool line)
    {
        if (size == 0) { return Point(true, center); }
        if (line)
        {
            string a = Position(Move(center, bearing, size / 2));
            string b = Position(Move(center, bearing + Math.PI, size / 2));
            return Geometry("LineString", $"[{a},{b}]");
        }
        string Corner(int i) => Position(Move(center, bearing + i * Math.PI / 2, size / Math.Sqrt(2)));
        return Geometry("Polygon", $"[[{Corner(0)},{Corner(1)},{Corner(2)},{Corner(3)},{Corner(0)}]]");
    }

    // Rotate the unit position towards its local north/east tangent. This
    // definition of bearing works at the poles as well as across the date line.
    private static (double X, double Y) Move((double X, double Y) center, double bearing, double metres)
    {
        const double rad = Math.PI / 180;
        var (sin, cos) = Math.SinCos(center.Y * rad);
        var (along, across) = Math.SinCos(metres / SphericalGeography.MongoDbRadius);
        double north = along * Math.Cos(bearing);
        double east = along * Math.Sin(bearing);
        double longitude = center.X + Math.Atan2(east, across * cos - north * sin) / rad;
        return (Math.IEEERemainder(longitude, 360), Math.Asin(across * sin + north * cos) / rad);
    }
}
