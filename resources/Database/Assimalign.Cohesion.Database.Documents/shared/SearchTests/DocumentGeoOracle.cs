using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

using Shouldly;

using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

namespace Assimalign.Cohesion.Database.Documents.Tests;

// A scan of the input values. Neither candidate discovery nor ordering calls Documents.
internal static class DocumentGeoOracle
{
    internal const string Create = "CREATE INDEX globe ON items(p) USING GEO";
    internal const string Drop = "DROP INDEX globe ON items";
    internal const string Origin = """{"type":"Point","coordinates":[0,0]}""";
    internal const string Point = """{"type":"Point","coordinates":[12,23]}""";
    internal const string Line = """{"type":"LineString","coordinates":[[179,10],[-179,12]]}""";
    internal const string North = """{"type":"Polygon","coordinates":[[[-135,80],[-45,80],[45,80],[135,80],[-135,80]]]}""";
    internal const string Multi = """{"type":"MultiPolygon","coordinates":[[[[1,1],[4,1],[1,4],[1,1]]],[[[40,1],[44,1],[40,5],[40,1]]]]}""";
    internal const string Empty = """{"type":"Point","coordinates":[]}""";
    private const string south = """{"type":"Polygon","coordinates":[[[-135,-80],[135,-80],[45,-80],[-45,-80],[-135,-80]]]}""";
    private const string dateLine = """{"type":"Polygon","coordinates":[[[170,-15],[-170,-15],[-170,15],[170,15],[170,-15]]]}""";
    private const string collection = """{"type":"GeometryCollection","geometries":[""" + Point + "," + Line + "," + North + "]}";
    private const string distance = "GEO_DISTANCE(d.p,@q)";
    private const string order = " ORDER BY " + distance;
    private const string within = "GEO_WITHIN(d.p,@q)";
    private const string intersects = "GEO_INTERSECTS(d.p,@q)";
    private const string nearby = "GEO_WITHIN_DISTANCE(d.p,@q,@r)";
    private const string select = "SELECT META(d).id AS id, " + distance + " AS dist FROM items d";
    internal const string Project = "SELECT META(d).id AS id, " + distance + " AS dist, " + within +
        " AS w, " + intersects + " AS i, " + nearby + " AS n FROM items d";
    private const int metres = 2_000_000;

    internal static IEnumerable<(string Id, byte[] Content)> InputRows()
    {
        int number = 0;
        foreach (var shape in Shapes())
        {
            string field = shape is null ? "" : ",\"p\":" + shape;
            string json = "{\"bucket\":" + (number % 3).ToString(CultureInfo.InvariantCulture) + field + "}";
            yield return ((number++).ToString("D3", CultureInfo.InvariantCulture), Encoding.UTF8.GetBytes(json));
        }
    }

    private static IEnumerable<string?> Shapes()
    {
        yield return null;
        yield return "null";
        yield return "[1,2]";
        yield return """{"type":"Feature","geometry":null,"properties":{}}""";
        yield return """{"type":"FeatureCollection","features":[]}""";
        yield return """{"type":"Point","coordinates":[200,3]}""";
        yield return """{"type":"Point","coordinates":[1,-91]}""";
        yield return """{"type":"Point","coordinates":[1,2,3]}""";
        yield return """{"type":"LineString","coordinates":[[0,0],[180,0]]}""";
        yield return """{"type":"Polygon","coordinates":[[[0,0],[3,3],[3,0],[0,3],[0,0]]]}""";
        yield return Empty;
        yield return Origin;
        yield return Point;
        yield return Line;
        yield return North;
        yield return south;
        yield return dateLine;
        yield return Multi;
        yield return collection;
        yield return """{"type":"Point","coordinates":[180,11]}""";
        yield return """{"type":"Point","coordinates":[-180,11]}""";
        yield return """{"type":"Point","coordinates":[30,90]}""";
        yield return """{"type":"Point","coordinates":[-90,-90]}""";
        yield return """{"type":"MultiPoint","coordinates":[[30,90],[40,-90],[0,0]]}""";
        yield return """{"type":"MultiLineString","coordinates":[[[175,2],[-175,2]],[[0,-20],[0,10]]]}""";
        yield return """{"type":"Polygon","coordinates":[[[-6,-6],[6,-6],[6,6],[-6,6],[-6,-6]],[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}""";
        yield return """{"type":"Point","coordinates":[12,23],"extra":{"crs":0},"bbox":[12,23,12,23]}""";
        var random = new Random(1642);
        for (int i = 0; i < 90; i++)
        {
            int x = random.Next(-179, 173), y = random.Next(-88, 82);
            int width = random.Next(1, 7), height = random.Next(1, 7);
            string coordinates = (i % 3) switch
            {
                0 => FormattableString.Invariant($"[{x},{y}]"),
                1 => FormattableString.Invariant($"[[{x},{y}],[{x + width},{y + height}]]"),
                _ => FormattableString.Invariant($"[[[{x},{y}],[{x + width},{y}],[{x},{y + height}],[{x},{y}]]]")
            };
            string kind = (i % 3) switch { 0 => "Point", 1 => "LineString", _ => "Polygon" };
            yield return "{\"type\":\"" + kind + "\",\"coordinates\":" + coordinates + "}";
        }
    }

    internal static IEnumerable<string> Queries(bool full)
    {
        yield return Origin;
        yield return """{"type":"Point","coordinates":[179,10]}""";
        yield return North;
        yield return dateLine;
        if (!full) { yield break; }
        yield return """{"type":"Point","coordinates":[-13,90]}""";
        yield return """{"type":"Point","coordinates":[45,-90]}""";
        yield return Point;
        yield return Line;
        yield return south;
        yield return Multi;
        yield return collection;
        yield return Empty;
    }

    internal static Dictionary<string, object?> Parameters(JsonElement query) => new() { ["q"] = query, ["r"] = metres };

    internal static IEnumerable<(string Sql, (string Id, decimal? Distance, bool? Within, bool? Intersects, bool? Nearby)[] Expected)>
        Cases(string json, Dictionary<string, double> points)
    {
        var query = DatabaseGeography.FromGeoJson(Encoding.UTF8.GetBytes(json));
        SphericalGeography.IsValid(query, out _).ShouldBeTrue();
        var rows = new List<(string Id, decimal? Distance, bool? Within, bool? Intersects, bool? Nearby)>();
        foreach (var (id, bytes) in InputRows())
        {
            using var input = JsonDocument.Parse(bytes);
            DatabaseGeography? stored = null;
            if (input.RootElement.TryGetProperty("p", out var field))
            {
                try { stored = DatabaseGeography.FromGeoJson(Encoding.UTF8.GetBytes(field.GetRawText())); }
                catch (DatabaseTypeException) { }
            }
            if (stored is null || !SphericalGeography.IsValid(stored, out _))
            {
                rows.Add((id, null, null, null, null));
                continue;
            }
            double? exact = SphericalGeography.Distance(stored, query, SphericalGeography.MongoDbRadius);
            bool close = SphericalGeography.WithinDistance(stored, query, metres, SphericalGeography.MongoDbRadius);
            if (stored.Geometry is { Kind: DatabaseGeometryKind.Point, IsEmpty: false } &&
                query.Geometry is { Kind: DatabaseGeometryKind.Point, IsEmpty: false })
            {
                points.Add(id, Haversine(stored.Geometry.Coordinates[0], query.Geometry.Coordinates[0]));
            }
            rows.Add((id, exact is { } number ? DocumentNumberOracle.Printed(number) : null, SphericalGeography.Covers(query, stored),
                SphericalGeography.Intersects(stored, query), close));
        }

        yield return (Project, rows.ToArray());
        yield return (select + " WHERE " + within, rows.Where(r => r.Within == true).ToArray());
        yield return (select + " WHERE " + intersects, rows.Where(r => r.Intersects == true).ToArray());
        yield return (select + " WHERE " + nearby, rows.Where(r => r.Nearby == true).ToArray());
        if (query.Geometry is not { Kind: DatabaseGeometryKind.Point, IsEmpty: false })
        {
            yield return (select + order + " LIMIT 13 OFFSET 3",
                rows.OrderBy(r => r.Distance).ThenBy(r => r.Id, StringComparer.Ordinal).Skip(3).Take(13).ToArray());
            yield break;
        }
        foreach (bool last in new[] { false, true })
        {
            var ordered = rows.OrderBy(r => last && !r.Distance.HasValue).ThenBy(r => r.Distance)
                .ThenBy(r => r.Id, StringComparer.Ordinal);
            string sort = order + (last ? " ASC NULLS LAST" : "");
            // Observe the complete order of every kind as well as bounded pages.
            if (json == Origin) { yield return (select + sort + " LIMIT 128", ordered.ToArray()); }
            yield return (select + sort + " LIMIT 13 OFFSET 3", ordered.Skip(3).Take(13).ToArray());
            yield return (select + " WHERE d.bucket=1" + sort + " LIMIT 17 OFFSET 8",
                ordered.Where(r => int.Parse(r.Id, CultureInfo.InvariantCulture) % 3 == 1).Skip(8).Take(17).ToArray());
            yield return (select + " WHERE " + nearby + " AND d.bucket<2" + sort + " LIMIT 7 OFFSET 1",
                ordered.Where(r => r.Nearby == true && int.Parse(r.Id, CultureInfo.InvariantCulture) % 3 < 2).Skip(1).Take(7).ToArray());
            yield return (select + sort + " LIMIT 30 OFFSET 99", ordered.Skip(99).Take(30).ToArray());
        }
    }

    internal static void CheckPoint(Dictionary<string, double> points, string id, decimal? distance, bool? nearby)
    {
        if (!points.TryGetValue(id, out double independent)) { return; }
        // One micrometre covers binary64 trig and OQL decimal rounding here.
        // The fixtures avoid ill-conditioned near-antipodes and no point pair
        // is within that tolerance of the two-million-metre threshold.
        distance.HasValue.ShouldBeTrue();
        Math.Abs((double)distance!.Value - independent).ShouldBeLessThan(1e-6);
        nearby.ShouldBe(independent <= metres);
    }

    private static double Haversine(DatabaseCoordinate a, DatabaseCoordinate b)
    {
        const double rad = Math.PI / 180;
        double lat = Math.Sin((b.Y - a.Y) * rad / 2), lon = Math.Sin((b.X - a.X) * rad / 2);
        double h = lat * lat + Math.Cos(a.Y * rad) * Math.Cos(b.Y * rad) * lon * lon;
        return 2 * SphericalGeography.MongoDbRadius * Math.Asin(Math.Sqrt(Math.Clamp(h, 0, 1)));
    }
}
