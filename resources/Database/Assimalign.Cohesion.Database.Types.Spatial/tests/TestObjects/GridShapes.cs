using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Types.Spatial.Tests;

internal static class GridShapes
{
    internal static DatabaseGeometry Next(Random random)
    {
        int x = random.Next(-2, 3), y = random.Next(-2, 3);
        int w = random.Next(1, 4), h = random.Next(1, 4);
        int dx = random.Next(2) == 0 ? w : -w;
        int dy = random.Next(2) == 0 ? w : -w;
        var a = new DatabaseCoordinate(x, y);
        var b = new DatabaseCoordinate(x + dx, y);
        var c = new DatabaseCoordinate(x, y + dy);
        var d = new DatabaseCoordinate(x + dx, y + dy);
        return random.Next(20) switch
        {
            0 => DatabaseGeometry.Create((DatabaseGeometryKind)random.Next(1, 8)),
            1 or 2 => Point(a),
            3 => Line(a, b),
            4 => Line(a, c),
            5 => Line(a, d),
            6 => Line(a, b, b, c),
            7 => Line(a, d, c, b),
            8 => Line(a, b, d, c, a),
            9 or 10 => Box(x, y, w, h),
            11 => DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [Line(a, b, c, a)]),
            12 => DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [Ring(x - 2, y - 2, 4, 4), Ring(x - 1, y - 1, 2, 2)]),
            13 => DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint, parts: [Point(a), Point(c), Point(d)]),
            14 => DatabaseGeometry.Create(DatabaseGeometryKind.MultiLineString, parts: [Line(b, a), Line(a, c)]),
            15 => DatabaseGeometry.Create(DatabaseGeometryKind.MultiPolygon, parts: [Box(x - 1, y - 1, 1, 1), Box(x, y, w, h)]),
            16 => DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection, parts: [Point(c), Line(a, b)]),
            17 => DatabaseGeometry.Create(DatabaseGeometryKind.GeometryCollection, parts: [Box(x, y, 1, 1), Point(new(x - 1, y))]),
            18 => DatabaseGeometry.Create(DatabaseGeometryKind.MultiLineString, parts: [Line(a, d), Line(b, c)]),
            _ => DatabaseGeometry.Create(DatabaseGeometryKind.MultiPoint, parts: [Point(a), Point(a)]),
        };
    }

    private static DatabaseGeometry Point(DatabaseCoordinate p) => DatabaseGeometry.Create(DatabaseGeometryKind.Point, [p]);

    private static DatabaseGeometry Line(params DatabaseCoordinate[] points) => DatabaseGeometry.Create(DatabaseGeometryKind.LineString, points);

    private static DatabaseGeometry Ring(int x, int y, int w, int h) =>
        Line(new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h), new(x, y));

    private static DatabaseGeometry Box(int x, int y, int w, int h) =>
        DatabaseGeometry.Create(DatabaseGeometryKind.Polygon, parts: [Ring(x, y, w, h)]);
}
