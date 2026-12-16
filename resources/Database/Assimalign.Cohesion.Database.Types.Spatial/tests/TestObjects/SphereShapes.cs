using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

internal static class SphereShapes
{
    internal static DatabaseGeography Next(Random random, int zone)
    {
        // Clustering the operands on the same grid patch makes contacts common.
        int pole = zone switch { 2 => 1, 3 => -1, _ => 0 };
        int origin = zone == 1 ? 180 : 0;
        int x = pole == 0 ? random.Next(-1, 2) * 5 : random.Next(-2, 2) * 90;
        int y = pole == 0 ? random.Next(-1, 2) * 5 : pole * (70 + 5 * random.Next(3));
        int w = pole == 0 ? random.Next(1, 3) * 5 : 90;
        int h = 5 * (pole == 0 ? 1 : pole);
        int choice = random.Next(12);
        var a = Coordinate(x, y);
        var b = Coordinate(x + w, y);
        var c = Coordinate(x, y + h);
        var d = Coordinate(x + w, y + h);
        if (pole != 0)
        {
            if (choice == 0) { return Point(Coordinate(x, 90 * pole)); }
            if (choice == 1) { return Line(a, Coordinate(x + 180, y)); }
            if (choice <= 3) { return Polygon(a, b, Coordinate(x + 180, y), Coordinate(x + 270, y), a); }
        }
        else
        {
            if (choice == 0) { return Point(Coordinate(0, 0)); }
            if (choice == 1) { return Line(Coordinate(x, 0), Coordinate(x + w, 0)); }
            if (choice == 2) { return Line(Coordinate(0, y), Coordinate(0, y + h)); }
        }
        return choice switch
        {
            3 or 4 or 5 => Point(a),
            6 => Line(a, b),
            7 => Line(a, c),
            8 => Line(a, d),
            9 => Polygon(a, b, c, a),
            10 => Polygon(a, c, d, b, a),
            _ => Polygon(a, b, d, c, a)
        };

        DatabaseCoordinate Coordinate(int lon, int lat)
        {
            lon += origin;
            if (lon > 180) { lon -= 360; }
            if (lon == 180 && random.Next(2) == 1) { lon = -180; }
            return new(lon, lat);
        }
    }

    private static DatabaseGeography Point(DatabaseCoordinate a) =>
        DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.Point, [a]));

    private static DatabaseGeography Line(DatabaseCoordinate a, DatabaseCoordinate b) =>
        DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [a, b]));

    private static DatabaseGeography Polygon(params DatabaseCoordinate[] path) =>
        DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.Polygon,
            parts: [DatabaseGeometry.Create(DatabaseGeometryKind.LineString, path)]));
}
