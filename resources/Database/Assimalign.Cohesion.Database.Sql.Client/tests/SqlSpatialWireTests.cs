using System.Collections.Generic;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlSpatialWireTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Client] - Spatial cells require a matching header and intact EWKB")]
    public void DecodeRow_InvalidShape_ShouldBeAProtocolFailure()
    {
        var point = DatabaseValueCodec.EncodeComponent(DatabaseGeometry.Parse("SRID=4326;POINT(1 2)"));
        var earth = DatabaseValueCodec.EncodeComponent(DatabaseGeography.Parse("POINT(1 2)"));
        // By hand, identical payloads with distinct family tags are still different wire types.
        static void Reject(byte[] bytes, DatabaseType header)
            => Should.Throw<ProtocolException>(() =>
                SqlExecuteExchange.DecodeRow(bytes,
                    [new SqlProtocolColumn("g", header, null, null)]));
        Reject(point, DatabaseType.Geography);
        Reject(earth, DatabaseType.Geometry);
        Reject(point, DatabaseType.Binary);
        Reject(point[..^1], DatabaseType.Geometry);
        Reject(earth[..^1], DatabaseType.Geography);
        Reject([(byte)DatabaseType.Vector], DatabaseType.Vector);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Geography parameter SRID zero becomes 4326 before evaluation and storage")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_ZeroSridGeography_ShouldNormalizeBeforeEvaluation(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        var zero = DatabaseGeography.Parse("SRID=0;POINT(1 2)");
        zero.Geometry.Srid.ShouldBe(0);
        var arguments = new Dictionary<string, object?> { ["g"] = zero };
        await connection.ExecuteAsync("CREATE TABLE t(g geography)", cancellationToken: token);
        await connection.ExecuteAsync("INSERT INTO t VALUES(@g)", arguments, token);
        var result = await connection.QueryAsync("SELECT @g,ST_SRID(@g),g,ST_SRID(g) FROM t", arguments, token);
        var row = result.ShouldHaveSingleItem();
        // PostGIS assigns WGS84 to unlabeled geography. The caller's input stays unchanged.
        var expected = DatabaseGeography.Parse("SRID=4326;POINT(1 2)");
        row.GetValue(0).ShouldBe(expected);
        row.GetValue(1).ShouldBe(4326);
        row.GetFieldValue<DatabaseGeography>(2).ShouldBe(expected);
        row.GetValue(3).ShouldBe(4326);
        zero.Geometry.Srid.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Spatial casts and functions agree over both transports")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_SpatialExpressions_ShouldPreserveResultTypes(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        foreach (string family in new[] { "geometry", "geography" })
        {
            var result = await connection.QueryAsync($"""
                SELECT ST_X(p),ST_Y(p),ST_Z(p),ST_SRID(p),ST_GeometryType(p),
                       ST_IsEmpty(p),ST_IsValid(p),ST_Contains(b,p),ST_Within(p,b),
                       ST_Covers(b,p),ST_Intersects(p,b),ST_Disjoint(p,b),ST_DWithin(p,b,0),
                       ST_Distance(p,b),p <-> b,p && p,ST_Length(p),ST_Area(p),
                       ST_AsEWKT(p),p::text,ST_AsText(p::bytea::{family}),
                       ST_AsText(ST_GeomFromGeoJSON(ST_AsGeoJSON(p))),
                       ST_AsText(ST_GeomFromEWKB(ST_AsEWKB(p))),
                       ST_AsText(ST_GeomFromWKB(ST_AsBinary(p),4326)),
                       ST_AsText(ST_GeogFromText('POINT(1 2)')::geometry),
                       ST_AsText(ST_SetSRID(ST_MakePoint(1,2),4326)),
                       ST_AsText(ST_GeomFromEWKT('SRID=4326;POINT(1 2)')),
                       ST_Distance(p,'SRID=4326;POINT EMPTY'::{family}),NULL::{family} && p
                FROM (SELECT ST_GeomFromText('POINT(1 2)',4326)::{family} AS p,
                             ST_MakeEnvelope(0,0,2,4,4326)::{family} AS b) AS t
                """, cancellationToken: token);
            // Hand calculation, an interior point has zero distance to its box, zero
            // area and length, no Z, and the same two ordinates in each encoding.
            const string point = "POINT(1 2)", ewkt = "SRID=4326;" + point;
            object?[] expected = [1d, 2d, null, 4326, "ST_Point", false, true, true, true,
                true, true, false, true, 0d, 0d, true, 0d, 0d, ewkt, ewkt,
                point, point, point, point, point, point, point, null, null];
            result.Columns.Count.ShouldBe(expected.Length);
            for (int i = 0; i < expected.Length; i++) { result[0].GetValue(i).ShouldBe(expected[i]); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Geometry and geography retain their wire tags and public value types")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_SpatialParameters_ShouldRoundTripBothDirections(bool tcp)
    {
        await using var harness = await SqlClientTestHarness.StartAsync(tcp: tcp);
        var token = SqlClientTestHarness.Timeout();
        await using var connection = await harness.Client.ConnectAsync(token);
        await connection.ExecuteAsync("CREATE TABLE shapes(p geometry(Point,3857),g geography)", cancellationToken: token);
        var geometry = DatabaseGeometry.Parse("SRID=3857;POINT(1 2)");
        var geography = DatabaseGeography.Parse("GEOMETRYCOLLECTION(POINT EMPTY,LINESTRING(179 0,-179 0))");
        var insert = new SqlCommand("INSERT INTO shapes VALUES (@p,@g)");
        insert.Parameters.Add("p", geometry);
        insert.Parameters.Add("g", geography);
        await connection.ExecuteAsync(insert, token);
        var arguments = new Dictionary<string, object?> { ["p"] = geometry, ["g"] = geography };
        var rows = await connection.QueryAsync("""
            SELECT p,g,@p AS planar,@g AS geographic,
                   ST_Distance(p,@p), ST_Length(g), p && @p, g <-> @g,
                   ST_AsText(g), ST_SRID(p), ST_IsValid(g), NULL::geography
            FROM shapes
            """, arguments, token);
        var row = rows.ShouldHaveSingleItem();
        foreach (int i in new[] { 0, 2 })
        {
            rows.Columns[i].Type.ShouldBe(DatabaseType.Geometry);
            ((byte)rows.Columns[i].Type).ShouldBe((byte)22);
            row.GetValue(i).ShouldBe(geometry);
            row.GetFieldValue<DatabaseGeometry>(i).ShouldBe(geometry);
            rows.Columns[i + 1].Type.ShouldBe(DatabaseType.Geography);
            ((byte)rows.Columns[i + 1].Type).ShouldBe((byte)23);
            row.GetValue(i + 1).ShouldBe(geography);
            row.GetFieldValue<DatabaseGeography>(i + 1).ShouldBe(geography);
        }
        // By hand, identical objects have zero separation. The equatorial arc
        // spans two degrees of the WGS84 major circle, in metres.
        row.GetValue(4).ShouldBe(0d);
        row.GetFieldValue<double>(5).ShouldBe(6378137 * System.Math.PI / 90, 1e-8);
        row.GetValue(6).ShouldBe(true);
        row.GetValue(7).ShouldBe(0d);
        row.GetValue(8).ShouldBe(geography.ToWkt());
        row.GetValue(9).ShouldBe(3857);
        row.GetValue(10).ShouldBe(true);
        row.GetValue(11).ShouldBeNull();

        var failure = await Should.ThrowAsync<SqlClientException>(async () =>
            await connection.QueryAsync("SELECT @p <-> ST_Point(1,2,4326)", arguments, token));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02055");
        failure.ConnectionUsable.ShouldBeTrue();
        var projected = await connection.QueryAsync("SELECT ST_Point(3,4),ST_GeogFromText('POINT EMPTY')", cancellationToken: token);
        projected[0].GetFieldValue<DatabaseGeometry>(0).ShouldBe(DatabaseGeometry.Parse("POINT(3 4)"));
        projected[0].GetFieldValue<DatabaseGeography>(1).ShouldBe(DatabaseGeography.Parse("POINT EMPTY"));
    }
}
