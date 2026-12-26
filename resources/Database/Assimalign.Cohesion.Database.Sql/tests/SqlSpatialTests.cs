using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlSpatialTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial I/O preserves kind, SRID, empties and coordinates")]
    [InlineData("Point", "POINT(1 2)")]
    [InlineData("LineString", "LINESTRING(0 0,1 0)")]
    [InlineData("Polygon", "POLYGON((0 0,90 0,0 90,0 0))")]
    [InlineData("MultiPoint", "MULTIPOINT((1 2),(3 4))")]
    [InlineData("MultiLineString", "MULTILINESTRING((0 0,1 0))")]
    [InlineData("MultiPolygon", "MULTIPOLYGON(((0 0,90 0,0 90,0 0)))")]
    [InlineData("GeometryCollection", "GEOMETRYCOLLECTION(POINT(1 2),LINESTRING(0 0,1 0))")]
    public async Task Select_EachKind_ShouldRoundTripBothFamilies(string kind, string wkt)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-io", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        foreach (string family in new[] { "geometry", "geography" })
        {
            foreach (string shape in new[] { wkt, kind.ToUpperInvariant() + " EMPTY" })
            {
                bool empty = shape != wkt;
                string text = "SRID=4326;" + shape;
                string cast = $"'{text}'::{family}({kind},4326)";
                var row = (await RowsAsync(session, $"""
                    SELECT ST_GeometryType(v), ST_IsEmpty(v), ST_IsValid(v), ST_SRID(v),
                           ST_AsText(v), ST_AsEWKT(v), v::text, ST_AsText(v::bytea::{family}),
                           ST_AsText(ST_GeomFromWKB(ST_AsBinary(v),4326)),
                           ST_AsEWKT(ST_GeomFromEWKB(ST_AsEWKB(v))),
                           ST_AsText(ST_GeomFromGeoJSON(ST_AsGeoJSON(v))),
                           ST_SRID(ST_SetSRID(v,0)), ST_AsText(ST_SetSRID(v,0)),
                           ST_Distance(v,v), ST_Intersects(v,v), ST_Contains(v,v), ST_Within(v,v),
                           ST_Covers(v,v), ST_Disjoint(v,v), ST_DWithin(v,v,0), v <-> v
                    FROM (SELECT {cast} AS v) AS data
                    """)).Single();
                // By hand, each shape is valid and normalized. Nonempty shapes cover
                // themselves with zero separation. An empty set has no nearest point.
                row.ShouldBe(new object?[] { "ST_" + kind, empty, true, 4326, shape, text, text,
                    shape, shape, text, shape, family == "geography" ? 4326 : 0, shape, empty ? null : 0d, !empty, !empty,
                    !empty, !empty, empty, !empty, empty ? null : 0d }, cast);
                var measures = (await RowsAsync(session, $"SELECT ST_Length(v),ST_Area(v) FROM (SELECT {cast} AS v) AS t")).Single();
                bool line = !empty && kind is "LineString" or "MultiLineString" or "GeometryCollection";
                bool polygon = !empty && kind is "Polygon" or "MultiPolygon";
                // One equatorial degree by hand. The triangle has area 90*90/2 on the plane
                // and is the GeographicLib PlanimeterTest octant on WGS84 (one square metre).
                measures[0].ShouldBeOfType<double>().ShouldBe(line ? family == "geometry" ? 1d : Math.PI * 6378137 / 180 : 0d, 1e-8);
                measures[1].ShouldBeOfType<double>().ShouldBe(polygon ? family == "geometry" ? 4050d : 63758202715511d : 0d,
                    polygon && family == "geography" ? 1d : 0d);
                string boxes = $"SELECT {cast} && {cast}";
                if (family == "geography" && !empty && kind != "Point")
                {
                    await RefuseAsync(session, boxes, "CS05057", kind);
                }
                else
                {
                    // A nonempty extent always meets itself.
                    (await RowsAsync(session, boxes)).Single()[0].ShouldBe(!empty);
                }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial constructors, casts and 2D accessors use unambiguous formats")]
    public async Task Select_Constructors_ShouldRespectInputAndOutputFormats()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-casts", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        // Hand-encoded little-endian WKB and EWKB. Type 1, SRID flag 0x20000000,
        // 4326 = 0x10e6, IEEE 754 coordinates 1 and 2.
        const string wkb = "0101000000000000000000F03F0000000000000040";
        const string ewkb = "0101000020E6100000000000000000F03F0000000000000040";
        const string json = """{"type":"Point","coordinates":[1,2]}""";
        const string text = "SRID=4326;POINT(1 2)";
        foreach (string family in new[] { "geometry", "geography" })
        {
            var row = (await RowsAsync(session, $"""
                SELECT ST_X(v),ST_Y(v),ST_Z(v),ST_AsBinary(v),ST_AsEWKB(v),v::bytea,ST_AsGeoJSON(v),
                       ST_AsEWKT(X'{ewkb}'::{family}),ST_AsText(X'{wkb}'::{family}),
                       ST_AsEWKT(ST_GeomFromGeoJSON('{json}')::{family}),
                       ST_AsEWKT(ST_GeomFromText('POINT(1 2)',4326)::{family}),
                       ST_AsEWKT(ST_GeomFromEWKT('{text}')::{family}),
                       ST_AsEWKT(ST_GeogFromText('POINT(1 2)')::{family}),
                       ST_AsText(ST_GeomFromWKB(X'{wkb}')::{family}),
                       ST_AsText(ST_MakePoint(1,2)::{family}),
                       ST_AsText(ST_Point(1,2)::{family}),
                       ST_AsEWKT(ST_Point(1,2,4326)::{family}),
                       ST_X('POINT EMPTY'::{family}),ST_Y('POINT EMPTY'::{family}),ST_Z('POINT EMPTY'::{family}),
                       ST_Area('POLYGON EMPTY'::{family}),ST_Length('LINESTRING EMPTY'::{family})
                FROM (SELECT {family} '{text}' AS v) AS data
                """)).Single();
            // Hand values from the coordinates and PostGIS ST_Z on a 2D point.
            row.Take(3).ShouldBe(new object?[] { 1d, 2d, null });
            row[3].ShouldBeOfType<byte[]>().ShouldBe(Convert.FromHexString(wkb));
            row[4].ShouldBeOfType<byte[]>().ShouldBe(Convert.FromHexString(ewkb));
            row[5].ShouldBeOfType<byte[]>().ShouldBe(Convert.FromHexString(ewkb));
            row.Skip(6).ShouldBe(new object?[] { json, text, "POINT(1 2)", text, text, text, text,
                "POINT(1 2)", "POINT(1 2)", "POINT(1 2)", text, null, null, null, 0d, 0d });
        }
        // By hand, a bare point has unknown planar SRID and acquires 4326 on conversion.
        (await RowsAsync(session, "SELECT ST_SRID(ST_MakePoint(1,2)::geography::geometry), ST_SRID(ST_GeomFromText('POINT(1 2)'))"))
            .Single().ShouldBe(new object?[] { 4326, 0 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial predicates distinguish interiors, edges, boxes and holes")]
    [InlineData("geometry")]
    [InlineData("geography")]
    public async Task Select_Within_ShouldRespectOperandOrderAndBoundary(string family)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-predicates", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        var row = (await RowsAsync(session, $"""
            SELECT ST_Within(p,rect),ST_Within(rect,p),ST_Contains(rect,p),
                   ST_Contains(rect,edge),ST_Covers(rect,edge),ST_Intersects(edge,rect),
                   ST_Disjoint(p,edge),p && p,p && edge,p && 'POINT EMPTY'::{family},
                   ST_Covers(rect,'LINESTRING(0 0,2 0)'::{family}),
                   ST_IsValid('POLYGON((0 0,2 2,0 2,2 0,0 0))'::{family})
            FROM (SELECT ST_MakeEnvelope(0,0,2,2)::{family} AS rect,
                'POINT(1 1)'::{family} AS p,'POINT(1 0)'::{family} AS edge) AS data
            """)).Single();
        // By hand, (1,1) is interior, the equator is a boundary, the bow tie crosses itself.
        row.ShouldBe(new object?[] { true, false, true, false, true, true, true, true, false, false, true, false });
        // A hole separates the two sets even though their planar boxes overlap.
        (await RowsAsync(session, """
            SELECT a && b, ST_Covers(a,b), ST_Intersects(a,b), ST_Distance(a,b), a <-> b,
                   ST_DWithin(a,b,1),ST_DWithin(a,b,0.99), ST_Area(a),ST_Length(a),
                   ST_Length('LINESTRING(0 0,3 4)'::geometry), ST_Area(ST_MakeEnvelope(0,0,2,3,3857))
            FROM (SELECT 'POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,1 3,3 3,3 1,1 1))'::geometry AS a,
                ST_Point(2,2) AS b) AS data
            """)).Single().ShouldBe(new object?[] { true, false, false, 1d, 1d, true, false, 12d, 0d, 5d, 6d });
        // By hand, the hole is two units wide, area is 16-4, polygon length zero,
        // and the 3-4-5 triangle and 2 by 3 envelope have length 5 and area 6.
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Geography measures match WGS84 bit for bit and published examples")]
    public async Task Select_Geography_ShouldUseWgs84UnlessSphereRequested()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-earth", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        const string p = "POINT(-72.1235 42.3521)";
        const string line = "LINESTRING(-72.1260 42.45,-72.123 42.1546)";
        const string route = "LINESTRING(-72.1260 42.45,-72.1240 42.45666,-72.123 42.1546)";
        const string area = "POLYGON((29 90,0 0,90 0,29 90))";
        var row = (await RowsAsync(session, $"""
            SELECT ST_Distance(p,l),ST_Distance(p,l,true),p <-> l,ST_Distance(p,l,false),
                   ST_Length(r),ST_Length(r,true),ST_Length(r,false),
                   ST_Area(a),ST_Area(a,true),ST_Area(a,false),
                   ST_DWithin(p,l,123.5),ST_DWithin(p,l,123.5,true),ST_DWithin(p,l,123.5,false)
            FROM (SELECT '{p}'::geography AS p,'{line}'::geography AS l,
                         '{route}'::geography AS r,'{area}'::geography AS a) AS data
            """)).Single();
        // PostGIS ST_Distance and ST_Length geography examples, tolerance one micrometre.
        row[0].ShouldBeOfType<double>().ShouldBe(123.802076746848, 1e-6);
        row[3].ShouldBeOfType<double>().ShouldBe(123.475736916397, 1e-6);
        row[4].ShouldBeOfType<double>().ShouldBe(34310.5703627284, 1e-6);
        row[6].ShouldBeOfType<double>().ShouldBe(34346.20609607416, 1e-6);
        // GeographicLib PlanimeterTest, WGS84 octant rounded to a square metre.
        row[7].ShouldBeOfType<double>().ShouldBe(63758202715511d, 1d);
        // Unit sphere octant times radius squared. Allow 0.1 square metre for rounding.
        row[9].ShouldBeOfType<double>().ShouldBe(Math.PI / 2 * Math.Pow(SphericalGeography.PostGisRadius, 2), 0.1);
        // The threshold lies strictly between the two published distances.
        row.Skip(10).ShouldBe(new object?[] { false, false, true });
        double distance = Wgs84Geography.Distance(DatabaseGeography.Parse(p), DatabaseGeography.Parse(line))!.Value;
        foreach (int i in new[] { 0, 1, 2 }) { Bits(i, distance); }
        foreach (int i in new[] { 4, 5 }) { Bits(i, Wgs84Geography.Length(DatabaseGeography.Parse(route))); }
        foreach (int i in new[] { 7, 8 }) { Bits(i, Wgs84Geography.Area(DatabaseGeography.Parse(area))); }
        void Bits(int i, double expected) =>
            BitConverter.DoubleToInt64Bits((double)row[i]!).ShouldBe(BitConverter.DoubleToInt64Bits(expected));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial overloads and casts are strict on NULL")]
    [InlineData("geometry")]
    [InlineData("geography")]
    public async Task Select_NullOperands_ShouldReturnNull(string family)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-null", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var expressions = new List<string>
        {
            "ST_GeomFromText(NULL)", "ST_GeomFromText('POINT(1 2)',NULL)", "ST_GeomFromEWKT(NULL)",
            "ST_GeogFromText(NULL)", "ST_GeomFromWKB(NULL)", "ST_GeomFromEWKB(NULL)", "ST_GeomFromGeoJSON(NULL)",
            "ST_MakePoint(1,NULL)", "ST_MakePoint(1,2,NULL)", "ST_Point(NULL,2)", "ST_Point(1,2,NULL)",
            "ST_MakeEnvelope(0,0,NULL,1)", "ST_MakeEnvelope(0,0,1,1,NULL)", "ST_SetSRID(v,4326)",
            "v::text", "v::bytea", "v::geometry", "v::geography", $"NULL::text::{family}", $"NULL::bytea::{family}",
            "ST_DWithin(v,p,1)", "ST_DWithin(p,p,NULL)", "v && p", "p <-> v", "v <-> p"
        };
        foreach (string name in new[] { "AsText", "AsEWKT", "AsBinary", "AsEWKB", "AsGeoJSON", "X", "Y", "Z",
                     "SRID", "GeometryType", "IsEmpty", "IsValid", "Area", "Length" })
        {
            expressions.Add($"ST_{name}(v)");
        }
        foreach (string name in new[] { "Distance", "Intersects", "Contains", "Within", "Covers", "Disjoint" })
        {
            expressions.Add($"ST_{name}(p,v)");
            expressions.Add($"ST_{name}(v,p)");
        }
        if (family == "geography")
        {
            expressions.AddRange(["ST_Distance(p,p,NULL)", "ST_DWithin(p,p,1,NULL)", "ST_Area(p,NULL)", "ST_Length(p,NULL)"]);
        }
        // PostGIS strict signatures, including the optional spheroid flag.
        var row = (await RowsAsync(session, $"SELECT {string.Join(",", expressions)} FROM (SELECT NULL::{family} AS v, 'POINT(1 1)'::{family} AS p) AS data")).Single();
        row.Length.ShouldBe(expressions.Count);
        for (int i = 0; i < row.Length; i++) { row[i].ShouldBeNull(expressions[i]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial assignments, defaults, checks, views and functions survive reopen")]
    public async Task OpenAsync_ConstrainedColumns_ShouldEnforceOnInsertAndUpdate()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("spatial-store", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await ExecuteAsync(session, """
                CREATE TABLE landmarks(id INTEGER PRIMARY KEY,
                    p geometry(Point,3857) DEFAULT ST_Point(2,3,3857) CHECK (ST_X(p) > 0),
                    g geography(Point,4326) DEFAULT 'POINT(0 0)'::geography,
                    any_shape geometry, world geography,
                    CHECK(ST_DWithin(g,'POINT(0 0)'::geography,150000)))
                """);
            await ExecuteAsync(session, "CREATE FUNCTION dist(a geography,b geography) RETURNS DOUBLE IMMUTABLE RETURN a <-> b");
            await ExecuteAsync(session, """
                CREATE VIEW places AS SELECT id, ST_AsEWKT(p) AS label, ST_AsText(g) AS position_text,
                    ST_GeometryType(any_shape) AS kind, dist(g,world) AS metres FROM landmarks
                """);
            await ExecuteAsync(session, "INSERT INTO landmarks(id,any_shape,world) VALUES(1,'LINESTRING(0 0,3 4)','POINT(0 0)')");
            await ExecuteAsync(session, "BEGIN");
            await ExecuteAsync(session, "UPDATE landmarks SET p=ST_Point(8,9,3857),g='POINT(1 0)'");
            await ExecuteAsync(session, "SAVEPOINT before_delete");
            await ExecuteAsync(session, "DELETE FROM landmarks");
            (await RowsAsync(session, "SELECT p FROM landmarks")).ShouldBeEmpty();
            await ExecuteAsync(session, "ROLLBACK TO SAVEPOINT before_delete");
            await ExecuteAsync(session, "COMMIT");
            await ExecuteAsync(session, "BEGIN");
            await ExecuteAsync(session, "UPDATE landmarks SET p=ST_Point(7,7,3857)");
            await ExecuteAsync(session, "ROLLBACK");
        }

        await using var reopened = SqlDatabaseEngine.Create("spatial-store", new() { StorageStrategy = storage.CaptureDurableImages() });
        var restored = await reopened.OpenDatabaseAsync("db");
        await using var reader = await restored.CreateSessionAsync();
        await ExecuteAsync(reader, "INSERT INTO landmarks(id) VALUES(2)");
        var rows = await RowsAsync(reader, "SELECT * FROM places ORDER BY id");
        // By hand, only the first update committed. An equatorial degree is pi*a/180 metres.
        rows[0].Take(4).ShouldBe(new object?[] { 1, "SRID=3857;POINT(8 9)", "POINT(1 0)", "ST_LineString" });
        rows[0][4].ShouldBeOfType<double>().ShouldBe(Math.PI * 6378137 / 180, 1e-8);
        rows[1].ShouldBe(new object?[] { 2, "SRID=3857;POINT(2 3)", "POINT(0 0)", null, null });
        await RefuseAsync(reader, "UPDATE landmarks SET g='LINESTRING(1 1,2 2)'", "CS02055", "POINT", "LineString");
        await RefuseAsync(reader, "UPDATE landmarks SET p='SRID=3857;LINESTRING(1 1,2 2)'", "CS02055", "POINT", "LineString");
        await ExecuteAsync(reader, "UPDATE landmarks SET g='SRID=0;POINT(0 0)'");
        (await RowsAsync(reader, "SELECT ST_SRID(g) FROM landmarks")).ShouldAllBe(row => (int)row[0]! == 4326);
        await RefuseAsync(reader, "INSERT INTO landmarks(id,p) VALUES(3,ST_Point(1,2,4326))", "CS02055", "3857", "4326");
        await RefuseAsync(reader, "INSERT INTO landmarks(id,g) VALUES(3,'LINESTRING(0 0,1 1)')", "CS02055", "POINT", "LineString");
        await RefuseAsync(reader, "UPDATE landmarks SET p=ST_Point(-1,2,3857)", "CS03038");
        await RefuseAsync(reader, "UPDATE landmarks SET g='POINT(2 0)'", "CS03038");
        await ExecuteAsync(reader, "DELETE FROM landmarks WHERE id=1");
        (await RowsAsync(reader, "SELECT id FROM places")).Single()[0].ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Recovery at every spatial write exposes either complete row")]
    public async Task OpenAsync_InterruptedUpdate_ShouldRestoreBothFamiliesAtomically()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy.CrashPointRecorder cuts;
        await using (var engine = SqlDatabaseEngine.Create("spatial-cuts", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t(p geometry, g geography)");
            await ExecuteAsync(session, "INSERT INTO t VALUES('POINT(1 1)','POINT(2 2)')");
            db.CheckpointDataStorage(CancellationToken.None);
            using (cuts = storage.RecordCrashPoints())
            {
                await ExecuteAsync(session, "UPDATE t SET p='LINESTRING(1 1,2 2)',g='POINT(3 3)'");
                db.CheckpointDataStorage(CancellationToken.None);
            }
        }
        var states = new HashSet<string>();
        for (int i = 0; i < cuts.Count; i++)
        {
            await using var engine = SqlDatabaseEngine.Create("spatial-cuts", new() { StorageStrategy = cuts.Open(i) });
            var db = await engine.OpenDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            var row = (await RowsAsync(session, "SELECT ST_AsText(p),ST_AsText(g) FROM t")).Single();
            // Atomic UPDATE permits exactly these two pairs, copied from the statements above.
            string state = (string)row[0]!;
            state.ShouldBeOneOf("POINT(1 1)", "LINESTRING(1 1,2 2)");
            row[1].ShouldBe(state == "POINT(1 1)" ? "POINT(2 2)" : "POINT(3 3)");
            states.Add(state);
        }
        states.Count.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial UNION ALL preserves only matching declarations")]
    [InlineData("geometry", "4326")]
    [InlineData("geography", "4326")]
    public async Task ExecuteAsync_UnionAll_ShouldRetainOnlyMatchingModifiers(string family, string srid)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-append", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        string point = $"{family}(POINT,{srid})";
        await ExecuteAsync(session, $"CREATE TABLE t(p {point},q {family}(LINESTRING,{srid}),r {family})");
        await ExecuteAsync(session, "INSERT INTO t VALUES('POINT(1 2)','LINESTRING(0 0,2 3)',NULL)");
        (await RowsAsync(session, "SELECT p FROM t UNION ALL SELECT p FROM t")).Count.ShouldBe(2);
        await ExecuteAsync(session, $"""
            CREATE TABLE copies AS SELECT p AS a, p AS b, p AS c FROM t
                UNION ALL SELECT CAST(p AS {point}),q,r FROM t
            """);
        (await RowsAsync(session, """
            SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='copies' ORDER BY ORDINAL_POSITION
            """)).ShouldBe([[point.ToUpperInvariant()], [family.ToUpperInvariant()], [family.ToUpperInvariant()]]);
        await RefuseAsync(session, "UPDATE copies SET a='LINESTRING(0 0,1 1)'", "CS02055");
        await RefuseAsync(session, "SELECT p FROM t UNION ALL SELECT p FROM t ORDER BY 1", "CS05057");
        if (family == "geometry")
        {
            await ExecuteAsync(session, """
                CREATE TABLE mixed AS SELECT p FROM t UNION ALL SELECT 'POINT(0 0)'::geometry(POINT,0)
                """);
            await ExecuteAsync(session, "INSERT INTO mixed VALUES ('SRID=3857;LINESTRING(1 1,2 2)')");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial SQL refuses ordering, equality, comparing set operations and B-tree keys before rows")]
    [InlineData("geometry")]
    [InlineData("geography")]
    public async Task ExecuteAsync_NonComparableTypes_ShouldRefuseKeysAndComparisons(string family)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-keys", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, $"CREATE TABLE t(id INT,p {family})");
        // Dialect choice, all spatial comparison constructs refuse even with zero rows.
        await RefuseAsync(session, "SELECT row_number() OVER w FROM t WINDOW w AS (PARTITION BY p)", "CS05057");
        await RefuseAsync(session, "SELECT id FROM t WINDOW w AS (PARTITION BY p)", "CS05057");
        foreach (string key in new[] { "p", $"CAST(NULL AS {family})" })
        {
            var error = await Should.ThrowAsync<SqlPlanningException>(() =>
                ExecuteAsync(session, $"SELECT row_number() OVER (PARTITION BY {key} ORDER BY id) FROM t"));
            error.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS05057");
        }
        foreach (string op in new[] { "=", "<>", "<", "<=", ">", ">=", "IS DISTINCT FROM" })
        {
            await RefuseAsync(session, $"SELECT p {op} p FROM t", "CS05057");
        }
        foreach (string sql in new[]
        {
            "SELECT p FROM t ORDER BY p", "SELECT p AS loc FROM t ORDER BY loc", "SELECT p FROM t ORDER BY 1",
            "SELECT id FROM t ORDER BY p", "SELECT MIN(p) FROM t", "SELECT MAX(p) FROM t",
            "SELECT DISTINCT p FROM t", "SELECT p FROM t GROUP BY p", "SELECT COUNT(DISTINCT p) FROM t",
            "SELECT * FROM t AS a JOIN t AS b ON a.p=b.p", "SELECT * FROM t AS a JOIN t AS b USING(p)",
            "SELECT p FROM t UNION SELECT p FROM t", "SELECT p FROM t INTERSECT ALL SELECT p FROM t",
            "SELECT p FROM t EXCEPT ALL SELECT p FROM t",
            "SELECT p FROM t EXCEPT SELECT p FROM t", "SELECT p FROM t INTERSECT SELECT p FROM t",
            "CREATE INDEX bad ON t(p)", "CREATE UNIQUE INDEX bad ON t(id,p)",
            $"CREATE TABLE a(p {family} PRIMARY KEY)", $"CREATE TABLE b(p {family} UNIQUE)",
            $"CREATE TABLE c(id INT,p {family},PRIMARY KEY(id,p))", "ALTER TABLE t ADD UNIQUE(p)"
        }) { await RefuseAsync(session, sql, "CS05057"); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Mixed SRIDs, including empty boxes, and malformed inputs are coded failures")]
    public async Task ExecuteAsync_SpatialFailures_ShouldPreserveReason()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-errors", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        const string a = "'SRID=0;POINT EMPTY'::geometry", b = "'SRID=4326;POINT(0 0)'::geometry";
        foreach (string op in new[] { "Distance", "Intersects", "Within", "Contains", "Covers", "Disjoint", "DWithin" })
        {
            await RefuseAsync(session, $"SELECT ST_{op}({a},{b}{(op == "DWithin" ? ",1" : "")})", "CS02055", "4326", "SRID");
        }
        await RefuseAsync(session, $"SELECT {a} && {b}", "CS02055", "4326", "SRID");
        await RefuseAsync(session, $"SELECT {a} <-> {b}", "CS02055", "4326", "SRID");
        foreach (string family in new[] { "geometry", "geography" })
        {
            await RefuseAsync(session, $"SELECT 'POINT(no)'::{family}", "CS02022", "CK02009");
            await RefuseAsync(session, $"SELECT X'0101'::{family}", "CS02022", "CK02009");
            await RefuseAsync(session, $"SELECT ST_X('LINESTRING(0 0,1 1)'::{family})", "CS02055", "Point", "LineString");
        }
        await RefuseAsync(session, "CREATE TABLE t(p geography(POINT,3857))", "CS00005");
        await RefuseAsync(session, "CREATE TABLE t(p geometry(POINT,-1))", "CS00005");
        await RefuseAsync(session, "CREATE TABLE t(p geometry(TRIANGLE))", "CS00005");
        await RefuseAsync(session, "SELECT ST_SetSRID('POINT(1 2)'::geography,3857)", "CS02022");
        await RefuseAsync(session, "SELECT 'SRID=3857;POINT(1 2)'::geography", "CS02022");
        await RefuseAsync(session, "SELECT 'POINT(0 91)'::geography", "CS02022");
        await RefuseAsync(session, "SELECT ST_Point(1,2,-1)", "CS02022");
        await RefuseAsync(session, "SELECT ST_GeomFromGeoJSON('not json')", "CS02022");
        await RefuseAsync(session, "SELECT ST_MakePoint(1,2,3)", "CS05057");
        await RefuseAsync(session, "SELECT 'POINT(1 2)'::geography && 'LINESTRING(0 0,1 1)'::geography",
            "CS05057", "Point", "LineString");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial EWKB takes the exact row limit inside the row and longer shapes outside it")]
    [InlineData("geometry")]
    [InlineData("geography")]
    public async Task Insert_LineString_ShouldStore503PointsInTheRowAndMoreOutside(string family)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-size", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        // By hand, 8092 - 16 stamp - 9 table - 1 tag - 13 EWKB header leaves 8053 bytes.
        static string Insert(int count) => $"INSERT INTO t VALUES('LINESTRING({string.Join(",", Enumerable.Range(0,count).Select(i => i % 2 == 0 ? "1 1" : "2 2"))})')";
        await ExecuteAsync(session, $"CREATE TABLE t(p {family})");
        var owner = SqlStorage.LargeValueOwner(db.Catalog.Tables.Single(table => table.Name == "t").ObjectId);
        await ExecuteAsync(session, Insert(503));
        db.DataStorage.GetOwnerPages(owner).ShouldBeEmpty();
        await ExecuteAsync(session, Insert(504));
        db.DataStorage.GetOwnerPages(owner).ShouldNotBeEmpty();
        (await RowsAsync(session, "SELECT ST_AsText(p) FROM t")).Select(row => ((string)row[0]!).Count(character => character == ',') + 1)
            .Order().ShouldBe([503, 504]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Contextual spatial literals use the operand family and numeric distance can order rows")]
    public async Task Select_TypedOperands_ShouldSupplyLiteralContext()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-context", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE TABLE pts(id INT, projected GEOMETRY(POINT), earth GEOGRAPHY(GEOMETRY), source GEOMETRY(GEOMETRY,3857))");
        await ExecuteAsync(session, """
            INSERT INTO pts VALUES (1, 'POINT(3 4)', 'POINT(1 0)', 'POINT(3 4)'),
                                   (2, 'POINT(0 0)', 'POINT(0 0)', 'LINESTRING(0 0,1 1)'),
                                   (3, 'SRID=4326;POINT(1 1)', NULL, NULL)
            """);
        var rows = await RowsAsync(session, """
            SELECT id, projected && 'POINT(0 0)', 'POINT(0 0)' <-> projected,
                   ST_Distance(earth,'POINT(0 0)'), ST_SRID(source)
            FROM pts WHERE id < 3 ORDER BY projected <-> ST_Point(0,0)
            """);
        // Hand values for matching points and a 3-4-5 triangle, then one equatorial degree.
        rows[0].ShouldBe(new object?[] { 2, true, 0d, 0d, 3857 });
        rows[1].Take(3).ShouldBe(new object?[] { 1, false, 5d });
        rows[1][3].ShouldBeOfType<double>().ShouldBe(Math.PI * 6378137 / 180, 1e-8);
        rows[1][4].ShouldBe(3857);
        // Explicit casts enforce the same kind/SRID constraint as a column.
        await RefuseAsync(session, "SELECT ST_Point(1,2)::geometry(LINESTRING)", "CS02055", "LINESTRING", "Point");
        (await RowsAsync(session, "SELECT ST_SRID('SRID=0;POINT(1 2)'::geography(POINT))")).ShouldBe([[4326]]);
        await RefuseAsync(session, "SELECT ST_Point(1,2,3857)::geography", "CS02022", "CK02014");
        await RefuseAsync(session, "SELECT ST_Distance(ST_Point(0,0),'POINT(0 0)'::geography)", "CS01006");
        await RefuseAsync(session, "SELECT ST_Point(0,0) && 'POINT(0 0)'::geography", "CS02055");
        await RefuseAsync(session, "SELECT ST_DWithin(ST_Point(0,0),ST_Point(1,1),-1)", "CS02055", "InvalidDistance");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial expressions retain their result families in persisted definitions")]
    public async Task OpenAsync_SpatialResults_ShouldPreserveReturnTypesAndColumnModifiers()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("spatial-definitions", new() { StorageStrategy = storage }))
        {
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t(id INT,p GEOMETRY)");
            await ExecuteAsync(session, "INSERT INTO t VALUES (1,ST_Point(2,3,4326))");
            await ExecuteAsync(session, "ALTER TABLE t ALTER COLUMN p TYPE GEOMETRY(POINT,4326)");
            await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN g GEOGRAPHY(POINT) DEFAULT ST_Point(1,2,4326)::geography");
            await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN p TO saved");
            await ExecuteAsync(session, "CREATE FUNCTION shifted(p geometry) RETURNS geometry IMMUTABLE RETURN ST_Point(ST_X(p)+1,ST_Y(p),ST_SRID(p))");
            await ExecuteAsync(session, "CREATE FUNCTION earth(p geometry) RETURNS geography IMMUTABLE RETURN p::geography");
            await ExecuteAsync(session, "CREATE VIEW positions AS SELECT id,shifted(saved) AS moved,earth(saved) AS original,g FROM t");
        }

        await using var reopened = SqlDatabaseEngine.Create("spatial-definitions", new() { StorageStrategy = storage.CaptureDurableImages() });
        await using var reader = await (await reopened.OpenDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(reader, "INSERT INTO t(id,saved) VALUES (2,'POINT(4 5)')");
        var rows = await RowsAsync(reader, "SELECT moved,original,g FROM positions ORDER BY id");
        // By hand, shifted adds one to X. The fast default and new row use identical geography.
        rows.Count.ShouldBe(2);
        for (int i = 0; i < rows.Count; i++)
        {
            int x = 2 + i * 2;
            rows[i][0].ShouldBe(DatabaseGeometry.Parse($"SRID=4326;POINT({x + 1} {x + 1})"));
            rows[i][1].ShouldBe(DatabaseGeography.Parse($"POINT({x} {x + 1})"));
            rows[i][2].ShouldBe(DatabaseGeography.Parse("POINT(1 2)"));
        }
        await RefuseAsync(reader, "UPDATE t SET saved=ST_Point(0,0,3857)", "CS02055", "3857", "4326");
        await RefuseAsync(reader, "UPDATE t SET g='LINESTRING(0 0,1 0)'", "CS02055", "POINT", "LineString");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial values remain self-delimiting in temporary rows")]
    public void TryDecode_TemporarySpatialValues_ShouldRoundTripAndRejectTruncation()
    {
        // Hand-built cells on both sides of the private unsigned tags 22 and 23.
        object?[] original = [DatabaseGeometry.Parse("SRID=3857;POINT(0 0)"), 1u, 2UL,
            DatabaseGeography.Parse("GEOMETRYCOLLECTION(POINT EMPTY,LINESTRING(1 2,3 4))"), null, "end"];
        SqlTempRowCodec.TryEncode(original, new SqlStatementMetrics(), out var bytes).ShouldBeTrue();
        SqlTempRowCodec.TryDecode(bytes, null, out var decoded).ShouldBeTrue();
        decoded.ShouldBe(original);
        for (int i = 0; i < bytes.Length; i++) { SqlTempRowCodec.TryDecode(bytes.AsSpan(0, i), null, out _).ShouldBeFalse(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Geography normalizes SRID zero at each input boundary")]
    [InlineData("'SRID=0;POINT(1 2)'::geography")]
    [InlineData("ST_GeogFromText('SRID=0;POINT(1 2)')")]
    [InlineData("ST_SetSRID('POINT(1 2)'::geography,0)")]
    [InlineData("ST_Point(1,2)::geography(POINT,0)")]
    [InlineData("ST_AsBinary(ST_Point(1,2))::geography(POINT,0)")]
    [InlineData("X'010100002000000000000000000000F03F0000000000000040'::geography")]
    public async Task Select_ZeroGeography_ShouldUseWgs84(string input)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-earth-input", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        // PostGIS gives unlabeled geography SRID 4326. The EWKB above explicitly encodes
        // an SRID of zero and little-endian doubles 1 and 2. Planar zero remains zero.
        (await RowsAsync(session, $"SELECT ST_SRID({input}),ST_SRID(ST_Point(1,2))")).ShouldBe([[4326, 0]]);
        (await RowsAsync(session, $"SELECT {input} <-> ST_GeogFromText('POINT(1 2)')")).ShouldBe([[0d]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Explicit geography SRID zero and defaults persist as WGS84")]
    public async Task OpenAsync_ZeroGeography_ShouldStoreWgs84()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("spatial-earth-store", new() { StorageStrategy = storage }))
        {
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t(id INT,g geography(Point,0) DEFAULT 'SRID=0;POINT(1 2)')");
            await ExecuteAsync(session, "INSERT INTO t(id) VALUES(1)");
            await ExecuteAsync(session, "ALTER TABLE t ADD COLUMN h geography DEFAULT ST_GeogFromText('SRID=0;POINT(1 2)')");
        }
        await using var opened = SqlDatabaseEngine.Create("spatial-earth-store", new() { StorageStrategy = storage.CaptureDurableImages() });
        await using var reader = await (await opened.OpenDatabaseAsync("db")).CreateSessionAsync();
        (await RowsAsync(reader, "SELECT ST_SRID(g),ST_SRID(h) FROM t")).ShouldBe([[4326, 4326]]);
        await ExecuteAsync(reader, "INSERT INTO t(id,g) VALUES(2,ST_GeogFromText('POINT(1 2)'))");
        await ExecuteAsync(reader, "UPDATE t SET g='SRID=4326;POINT(1 2)'");
        (await RowsAsync(reader, "SELECT g <-> h FROM t")).ShouldBe([[0d], [0d]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Domain assignments retain the declared spatial subtype and SRID")]
    [InlineData("INSERT INTO t VALUES(2,'LINESTRING(0 0,1 1)')")]
    [InlineData("INSERT INTO t VALUES(2,'SRID=3857;POINT(1 1)')")]
    [InlineData("UPDATE t SET p=ST_Point(1,2,3857)")]
    [InlineData("UPDATE t SET p='LINESTRING(0 0,1 1)'")]
    [InlineData("MERGE INTO t USING s ON t.id=s.id WHEN MATCHED THEN UPDATE SET p=s.g")]
    [InlineData("MERGE INTO t USING s ON t.id=s.id WHEN NOT MATCHED THEN INSERT VALUES(s.id,s.g)")]
    [InlineData("ALTER TABLE s ALTER COLUMN g TYPE pt")]
    [InlineData("ALTER TABLE s ADD COLUMN bad pt DEFAULT 'LINESTRING(0 0,1 1)'")]
    [InlineData("SELECT 'LINESTRING(0 0,1 1)'::pt")]
    [InlineData("SELECT ST_Point(1,1,3857)::pt")]
    [InlineData("SELECT accept_pt(g) FROM s")]
    [InlineData("SELECT make_pt(g) FROM s")]
    public async Task ExecuteAsync_DomainAssignment_ShouldRejectIncompatibleShape(string sql)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-domain-write", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN pt AS GEOMETRY(POINT,4326)");
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY,p pt DEFAULT 'POINT(2 3)')");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'POINT(1 1)')");
        await ExecuteAsync(session, "CREATE TABLE s(id INT,g geometry)");
        await ExecuteAsync(session, "INSERT INTO s VALUES(1,'SRID=4326;LINESTRING(0 0,1 1)'),(2,'SRID=3857;POINT(2 2)')");
        await ExecuteAsync(session, "CREATE FUNCTION accept_pt(v pt) RETURNS INT IMMUTABLE RETURN ST_SRID(v)");
        await ExecuteAsync(session, "CREATE FUNCTION make_pt(v geometry) RETURNS pt IMMUTABLE RETURN v");
        // A domain assignment has the same mismatch diagnostic as GEOMETRY(POINT,4326).
        await RefuseAsync(session, sql, "CS02055", "4326");
        (await RowsAsync(session, "SELECT id,ST_SRID(p) FROM t")).ShouldBe([[1, 4326]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A column default respects its spatial domain during DDL")]
    public async Task ExecuteAsync_IncompatibleDomainDefault_ShouldRejectTable()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-column-default", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN pt AS geometry(POINT,4326)");
        // DEFAULT expression conversion uses the same planning error as a direct column.
        foreach (string type in new[] { "geometry(POINT,4326)", "pt" })
        {
            await RefuseAsync(session, $"CREATE TABLE bad(p {type} DEFAULT ST_Point(2,3,3857))", "CS05013", "4326", "3857");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Opening a geography modifier requires a stored SRID of 4326")]
    [InlineData(0)]
    [InlineData(-1)]
    public void Open_InvalidGeographyModifier_ShouldRefuseDamagedCatalog(int srid)
    {
        // Arrange a complete single-column table record. Verify the image opens
        // before changing only the last field, the SRID (-1 means absent).
        static byte[] TableRecord(int storedSrid)
            => new DatabaseKeyWriter().AppendInt32(1).AppendInt64(1)
                .AppendString("dbo", Collation.Binary).AppendString("places", Collation.Binary).AppendInt32(1)
                .AppendString("g", Collation.Binary).AppendInt8((sbyte)DatabaseType.Geography)
                .AppendInt32(-1).AppendInt32(-1).AppendInt32(-1).AppendBoolean(true).AppendNull()
                .AppendInt32(0).AppendInt8((sbyte)DatabaseObjectOwner.Adhoc).AppendNull()
                .AppendInt32(10).AppendInt32(0).AppendInt32(-1).AppendInt32(0).AppendNull().AppendInt32(0)
                .AppendInt8(0).AppendNull().AppendBoolean(false)
                .AppendBoolean(true).AppendInt32((int)DatabaseGeometryKind.Point).AppendInt32(storedSrid).ToArray();

        using var storage = SqlTestCatalog.CreateStorage("spatial-catalog");
        var location = SqlTestCatalog.Insert(storage, TableRecord(4326));
        SqlTestCatalog.Open(storage).Tables.ShouldHaveSingleItem().Name.ShouldBe("places");
        SqlTestCatalog.Update(storage, location.PageId, location.SlotIndex, TableRecord(srid));

        // Act
        var failure = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06059");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Geography declarations show the same SRID before and after reopen")]
    public async Task OpenAsync_GeographyDeclarations_ShouldKeepCanonicalColumnTypes()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("spatial-columns", new() { StorageStrategy = storage }))
        {
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await ExecuteAsync(session, "CREATE DOMAIN pt AS geography(POINT)");
            await ExecuteAsync(session, """
                CREATE TABLE places(a GEOGRAPHY(POINT), b GEOGRAPHY(POINT,0),
                    c GEOGRAPHY(POINT,4326), d GEOGRAPHY, e pt, f geometry(POINT,0), g geometry(POLYGON), h geometry)
                """);
            await CheckColumnsAsync(session);
        }

        // Act
        await using var opened = SqlDatabaseEngine.Create("spatial-columns", new() { StorageStrategy = storage.CaptureDurableImages() });
        await using var reader = await (await opened.OpenDatabaseAsync("db")).CreateSessionAsync();

        // Assert
        await CheckColumnsAsync(reader);

        static async Task CheckColumnsAsync(SqlDatabaseSession session)
        {
            const string point = "GEOGRAPHY(POINT,4326)";
            (await RowsAsync(session, """
                SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_NAME='places' ORDER BY ORDINAL_POSITION
                """)).ShouldBe([[point], [point], [point], ["GEOGRAPHY"], [point], ["GEOMETRY(POINT,0)"], ["GEOMETRY(POLYGON)"], ["GEOMETRY"]]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Domain modifiers and checks survive reopen and interrupted writes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAsync_SpatialDomain_ShouldPreserveChecksAndSrid(bool nested)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy.CrashPointRecorder cuts;
        string name = nested ? "child" : "pt";
        await using (var engine = SqlDatabaseEngine.Create("spatial-domain-store", new() { StorageStrategy = storage }))
        {
            var db = await engine.CreateDatabaseAsync("db");
            await using var session = await db.CreateSessionAsync();
            await ExecuteAsync(session, "CREATE DOMAIN pt AS geometry(POINT,4326) CHECK (ST_X(VALUE)>0)");
            if (nested) { await ExecuteAsync(session, "CREATE DOMAIN child AS pt CHECK (ST_Y(VALUE)>0)"); }
            await ExecuteAsync(session, $"CREATE TABLE t(id INT,p {name} DEFAULT 'POINT(2 3)')");
            await ExecuteAsync(session, "INSERT INTO t(id) VALUES(1)");
            await ExecuteAsync(session, $"ALTER TABLE t ADD COLUMN q {name} DEFAULT 'POINT(5 6)'");
            await ExecuteAsync(session, $"CREATE FUNCTION label(v {name}) RETURNS INT IMMUTABLE RETURN ST_SRID(v)");
            await ExecuteAsync(session, $"CREATE FUNCTION origin() RETURNS {name} IMMUTABLE RETURN 'POINT(1 1)'");
            db.CheckpointDataStorage(CancellationToken.None);
            using (cuts = storage.RecordCrashPoints())
            {
                await ExecuteAsync(session, "UPDATE t SET p='POINT(4 5)'");
                db.CheckpointDataStorage(CancellationToken.None);
            }
        }

        // Check both the durable store and every image captured while the UPDATE committed.
        var states = new HashSet<string>();
        for (int i = -1; i < cuts.Count; i++)
        {
            await using var engine = SqlDatabaseEngine.Create("spatial-domain-store",
                new() { StorageStrategy = i < 0 ? storage.CaptureDurableImages() : cuts.Open(i) });
            await using var reader = await (await engine.OpenDatabaseAsync("db")).CreateSessionAsync();
            var row = (await RowsAsync(reader, "SELECT p::text,ST_SRID(q) FROM t")).Single();
            string state = (string)row[0]!;
            state.ShouldBeOneOf("SRID=4326;POINT(2 3)", "SRID=4326;POINT(4 5)");
            if (i >= 0) { states.Add(state); }
            row[1].ShouldBe(4326);
            (await RowsAsync(reader, $"SELECT ST_SRID('POINT(1 2)'::{name}),label('POINT(1 2)'),ST_SRID(origin())"))
                .ShouldBe([[4326, 4326, 4326]]);
            await RefuseAsync(reader, "UPDATE t SET p='SRID=3857;POINT(1 1)'", "CS02055");
            await RefuseAsync(reader, "INSERT INTO t(id,p) VALUES(2,'LINESTRING(0 0,1 1)')", "CS02055");
            await RefuseAsync(reader, "UPDATE t SET q='POINT(-1 2)'", "CS03038");
            if (nested) { await RefuseAsync(reader, "SELECT 'POINT(1 -1)'::child", "CS03038"); }
        }
        states.Count.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CREATE TABLE AS keeps declared spatial modifiers across reopen")]
    [InlineData("p", "t")]
    [InlineData("CAST(p AS geometry(POINT,4326))", "t")]
    [InlineData("'POINT(1 2)'::geometry(POINT,4326)", "t")]
    [InlineData("b.p", "t a LEFT JOIN t b ON a.id=b.id")]
    [InlineData("a.p", "t a RIGHT JOIN t b ON a.id=b.id")]
    [InlineData("p", "(SELECT p FROM t) a")]
    public async Task OpenAsync_TableAs_ShouldKeepDeclaredSpatialType(string projection, string source)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("spatial-table-as", new() { StorageStrategy = storage }))
        {
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await ExecuteAsync(session, "CREATE TABLE t(id INT,p geometry(POINT,4326) NOT NULL)");
            await ExecuteAsync(session, "INSERT INTO t VALUES(1,'POINT(1 2)')");
            await ExecuteAsync(session, $"CREATE TABLE c AS SELECT {projection} AS saved, ST_Point(3,4,4326) AS loose FROM {source}");
        }
        await using var opened = SqlDatabaseEngine.Create("spatial-table-as", new() { StorageStrategy = storage.CaptureDurableImages() });
        await using var reader = await (await opened.OpenDatabaseAsync("db")).CreateSessionAsync();
        await RefuseAsync(reader, "UPDATE c SET saved='LINESTRING(1 2,3 4)'", "CS02055");
        await RefuseAsync(reader, "INSERT INTO c(saved) VALUES(ST_Point(1,2,3857))", "CS02055");
        await ExecuteAsync(reader, "UPDATE c SET saved='POINT(1 2)', loose='SRID=3857;LINESTRING(0 0,1 1)'");
        (await RowsAsync(reader, "SELECT ST_SRID(saved),ST_SRID(loose) FROM c")).ShouldBe([[4326, 3857]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An empty table copy keeps geography and spatial domains")]
    public async Task ExecuteAsync_TableAsNoData_ShouldRetainGeographyAndDomain()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-table-copy", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN pt AS geometry(POINT,4326) CHECK (ST_X(VALUE)>0)");
        await ExecuteAsync(session, "CREATE TABLE t(p pt,g geography(POINT,0))");
        await ExecuteAsync(session, "CREATE TABLE c AS SELECT *, 'POINT(2 3)'::pt AS q FROM t WITH NO DATA");
        await RefuseAsync(session, "INSERT INTO c(g) VALUES('LINESTRING(0 0,1 1)')", "CS02055");
        await RefuseAsync(session, "INSERT INTO c(q) VALUES('POINT(-1 2)')", "CS03038");
        await RefuseAsync(session, "INSERT INTO c(p) VALUES('SRID=3857;POINT(1 2)')", "CS02055");
        await ExecuteAsync(session, "INSERT INTO c VALUES('POINT(1 2)','POINT(1 2)','POINT(1 2)')");
        (await RowsAsync(session, "SELECT ST_SRID(p),ST_SRID(g),ST_SRID(q) FROM c")).ShouldBe([[4326, 4326, 4326]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A spatial domain validates its own default")]
    [InlineData("geometry(POINT,4326)", "LINESTRING(1 2,3 4)")]
    [InlineData("geometry(POINT,4326)", "SRID=3857;POINT(1 2)")]
    [InlineData("geography(POINT)", "LINESTRING(1 2,3 4)")]
    public async Task ExecuteAsync_SpatialDomain_ShouldValidateDefault(string type, string value)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-domain-default", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await RefuseAsync(session, $"CREATE DOMAIN pt AS {type} DEFAULT '{value}'", "CS02055");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Nested geography domains inherit the SRID, default and checks")]
    public async Task ExecuteAsync_NestedGeography_ShouldInheritDomain()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-domain-earth", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN pt AS geography(POINT,0) DEFAULT 'SRID=0;POINT(1 2)' NOT NULL CHECK (ST_X(VALUE)>0)");
        await ExecuteAsync(session, "CREATE DOMAIN child AS pt");
        await ExecuteAsync(session, "CREATE TABLE t(p child)");
        await ExecuteAsync(session, "INSERT INTO t DEFAULT VALUES");
        (await RowsAsync(session, "SELECT p::text FROM t")).ShouldBe([["SRID=4326;POINT(1 2)"]]);
        await RefuseAsync(session, "SELECT NULL::child", "CS03038");
        await RefuseAsync(session, "SELECT 'POINT(-1 2)'::child", "CS03038");
        await RefuseAsync(session, "UPDATE t SET p='LINESTRING(0 0,1 1)'", "CS02055");
        await RefuseAsync(session, "DROP DOMAIN pt", "CS03302");
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code, params string[] details)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            var result = await ExecuteAsync(session, sql);
            if (result is DatabaseResultSet rows)
            {
                await using var resultSet = rows;
                await foreach (var _ in rows.GetRowsAsync(CancellationToken.None)) { }
            }
        }, sql);
        error.Diagnostics.Select(d => d.Code).ShouldContain(code, sql + " " + error.Message);
        foreach (string detail in details) { error.Message.ShouldContain(detail, Case.Sensitive); }
    }
}
