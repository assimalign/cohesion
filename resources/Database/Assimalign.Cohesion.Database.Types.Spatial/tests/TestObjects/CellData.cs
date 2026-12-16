using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

internal static class CellData
{
    internal static DatabaseGeometry Point(DatabaseCoordinate p) => DatabaseGeometry.Create(DatabaseGeometryKind.Point, [p]);

    internal static DatabaseGeometry[] PlanarValues(Random random, int count)
    {
        var values = new DatabaseGeometry[count];
        values[0] = DatabaseGeometry.Parse("POLYGON((0 0,4096 0,4096 4096,0 4096,0 0),(32 32,32 4064,4064 4064,4064 32,32 32))");
        values[1] = DatabaseGeometry.Parse("LINESTRING(0 0,4096 4096)");
        values[2] = DatabaseGeometry.Parse("MULTIPOINT((0 0),(2048 2048),(4096 4096))");
        values[3] = DatabaseGeometry.Parse("MULTIPOLYGON(((0 0,600 0,0 600,0 0)),((4000 4000,4096 4000,4096 4096,4000 4000)))");
        for (int i = 4; i < count; i++)
        {
            var p = PlanarPosition(random, i);
            int size = random.Next(2, 24);
            var end = new DatabaseCoordinate(p.X + size, p.Y + size);
            values[i] = (i % 40) switch
            {
                0 => values[i - 1],
                1 or 2 => Line(p, end),
                3 => Triangle(p, size),
                4 => DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint, parts: [Point(p), Point(end)]),
                5 => DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection, parts: [Point(p), Triangle(end, 3)]),
                6 => Frame(p, size + 4),
                _ => Point(p)
            };
        }
        return values;
    }

    internal static DatabaseCoordinate PlanarPosition(Random random, int i) => (i % 5) switch
    {
        0 => new(random.Next(2008, 2088), random.Next(2008, 2088)),
        1 => new(128 * random.Next(32), 128 * random.Next(32)),
        _ => new(random.Next(4064), random.Next(4064))
    };

    internal static DatabaseGeometry Triangle(DatabaseCoordinate p, int size)
    {
        return DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [
            Line(p, new(p.X + size, p.Y), new(p.X, p.Y + size), p)]);
    }

    private static DatabaseGeometry Frame(DatabaseCoordinate p, int size)
    {
        return DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [Square(0), Square(2)]);

        DatabaseGeometry Square(int offset)
        {
            var a = new DatabaseCoordinate(p.X + offset, p.Y + offset);
            var b = new DatabaseCoordinate(p.X + size - offset, p.Y + size - offset);
            return Line(a, new(b.X, a.Y), b, new(a.X, b.Y), a);
        }
    }

    internal static DatabaseGeography[] GeographicValues(Random random, int count)
    {
        string[] examples = [
            "LINESTRING(179 0,-179 0)", "LINESTRING(-45 60,45 60)", "LINESTRING(0 -70,180 -70)",
            "POLYGON((178 -5,-178 -5,-178 5,178 5,178 -5),(179 -2,179 2,-179 2,-179 -2,179 -2))",
            "POLYGON((0 85,90 85,180 85,-90 85,0 85))", "POLYGON((0 -85,90 -85,180 -85,-90 -85,0 -85))",
            "POLYGON((0 2,90 2,180 2,-90 2,0 2))", "MULTIPOINT((0 0),(0 90),(0 -90))",
            "MULTILINESTRING((179 5,-179 3),(44 2,46 5))",
            "MULTIPOLYGON(((0 10,10 10,10 20,0 10)),((25 10,35 10,35 20,25 10)))",
            "POINT(180 0)", "POINT(-180 0)", "POINT(45 0)", "POINT(90 90)", "POINT(-90 -90)"
        ];
        var values = new DatabaseGeography[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = i < examples.Length ? DatabaseGeography.Parse(examples[i]) :
                i % 29 == 0 ? values[i - 1] : GeographicPoint(GeographicPosition(random, i));
        }
        return values;
    }

    internal static DatabaseCoordinate GeographicPosition(Random random, int i)
    {
        double lon = random.NextDouble() * 360 - 180;
        double lat = random.NextDouble() * 160 - 80;
        return (i % 8) switch
        {
            0 => new(lon, 90 - random.NextDouble() * 4),
            1 => new(lon, -90 + random.NextDouble() * 4),
            2 => new(Wrap(180 + random.NextDouble() * 4 - 2), lat / 10),
            3 => new(45 + random.NextDouble() - 0.5, lat / 20),
            4 => new(45 * random.Next(-4, 5), 0),
            _ => new(lon, lat)
        };
    }

    internal static DatabaseGeography GeographicPoint(DatabaseCoordinate p) =>
        DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.Point, [p], srid: 4326));

    internal static DatabaseGeography GeographicRegion(DatabaseCoordinate p, int size)
    {
        double latitude = Math.Clamp(p.Y, -89, 89);
        double other = latitude + (latitude > 0 ? -size : size);
        var a = new DatabaseCoordinate(Wrap(p.X - size), latitude);
        var b = new DatabaseCoordinate(Wrap(p.X + size), latitude);
        return DatabaseGeography.Create(DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [
            DatabaseGeometry.Create(DatabaseGeometryKind.LineString, [a, b, new(p.X, other), a], srid: 4326)], srid: 4326));
    }

    private static double Wrap(double x) => x > 180 ? x - 360 : x < -180 ? x + 360 : x;

    private static DatabaseGeometry Line(params DatabaseCoordinate[] path) => DatabaseGeometry.Create(DatabaseGeometryKind.LineString, path);
}
