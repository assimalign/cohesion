using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Database.Types.Spatial;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentGeoOracle;
using static Assimalign.Cohesion.Database.Documents.Tests.DocumentSearchTests;
using static Assimalign.Cohesion.Database.Documents.Tests.DocumentVectorTests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentGeoTests
{
    private const string select = "SELECT META(d).id FROM items d";
    private const string origin = "{type:'Point',coordinates:[0,0]}";
    private const string polygon = "{type:'Polygon',coordinates:[[[0,0],[10,0],[0,10],[0,0]]]}";
    private const string distance = " ORDER BY GEO_DISTANCE(d.p," + origin + ")";
    private const string within = "GEO_WITHIN(d.p," + polygon + ")";

    [Fact(DisplayName = "Cohesion Test [Documents] - GEO includes an exact edge, vertex and distance and removes duplicate and false hits")]
    public async Task Execute_ClosedBoundaries_ShouldRecheckEachDocumentOnce()
    {
        await using var engine = DocumentDatabaseEngine.Create("boundaries", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES " +
            "('vertex',{p:" + origin + "}),('edge',{p:{type:'Point',coordinates:[5,0]}})," +
            "('outside',{p:{type:'Point',coordinates:[9,9]}})," +
            "('cross',{p:{type:'LineString',coordinates:[[-5,2],[12,2]]}})," +
            "('inside',{p:{type:'LineString',coordinates:[[1,1],[2,2]]}})");
        double exact = SphericalGeography.Distance(new DatabaseCoordinate(5, 0),
            new DatabaseCoordinate(0, 0), SphericalGeography.MongoDbRadius);

        for (int phase = 0; phase < 2; phase++)
        {
            if (phase == 1) { await session.ExecuteAsync(Create); }
            (await IdsAsync(session, select + " WHERE " + within)).ShouldBe(["edge", "inside", "vertex"]);
            if (phase == 1) { session.LastQueryIndexEntriesRead.ShouldBeGreaterThan(5); }
            (await IdsAsync(session, select + " WHERE GEO_INTERSECTS(d.p," + polygon + ")"))
                .ShouldBe(["cross", "edge", "inside", "vertex"]);
            foreach (double metres in new[] { exact, Math.BitDecrement(exact) })
            {
                var parameters = new Dictionary<string, object?> { ["m"] = metres };
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(select +
                    " WHERE GEO_WITHIN_DISTANCE(d.p," + origin + ",@m) AND META(d).id='edge'", parameters, CancellationToken.None);
                var ids = new List<string>();
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { ids.Add(row.GetString(0)!); }
                ids.Count.ShouldBe(metres == exact ? 1 : 0);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Invalid GEO arguments refuse on an empty collection")]
    [InlineData("""GEO_DISTANCE(p,{"type":"Point","coordinates":[1,91]})""")]
    [InlineData("GEO_DISTANCE(p,{type:'Point',type:'Point',coordinates:[0,0]})")]
    [InlineData("GEO_DISTANCE(p,{type:'Point',coordinates:[0,0],coordinates:[1,1]})")]
    [InlineData("GEO_DISTANCE(p,null)")]
    [InlineData("GEO_DISTANCE(p,[0,0])")]
    [InlineData("GEO_DISTANCE(p,{type:'Feature',geometry:null})")]
    [InlineData("GEO_INTERSECTS(p,{type:'Point',coordinates:[0,0,0]})")]
    [InlineData("GEO_WITHIN(p,{type:'Point',coordinates:[0,0],crs:null})")]
    [InlineData("GEO_DISTANCE(p,{type:'Point',coordinates:[-181,1]})")]
    [InlineData("GEO_WITHIN(p,{type:'Polygon',coordinates:[[[0,0],[1,1],[1,0],[0,1],[0,0]]]})")]
    [InlineData("GEO_WITHIN_DISTANCE(p," + origin + ",-1)")]
    [InlineData("GEO_WITHIN_DISTANCE(p," + origin + ",-1e-40)")]
    [InlineData("GEO_WITHIN_DISTANCE(p," + origin + ",null)")]
    [InlineData("GEO_WITHIN_DISTANCE(p," + origin + ",1e400)")]
    public async Task Bind_InvalidGeoLiteral_ShouldRefuseBeforeReading(string call)
    {
        await using var engine = DocumentDatabaseEngine.Create("invalid", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");

        await RefuseAsync(session, "SELECT " + call + " FROM items", "CD02034");
        await session.ExecuteAsync(Create);
        await RefuseAsync(session, "EXPLAIN SELECT " + call + " FROM items", "CD02034");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Invalid GeoJSON and nonfinite metre parameters refuse before scanning")]
    public async Task Bind_InvalidGeoParameters_ShouldFailOnEmptyCollection()
    {
        await using var engine = DocumentDatabaseEngine.Create("parameters", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(Create);
        using var invalid = JsonDocument.Parse("""{"type":"Point","coordinates":[1e400,0]}""");
        using var good = JsonDocument.Parse(Origin);
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -1d, 0d })
        {
            var parameters = Parameters(value == 0 ? invalid.RootElement : good.RootElement);
            parameters["r"] = value;
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync(select + " WHERE GEO_WITHIN_DISTANCE(d.p,@q,@r)", parameters, CancellationToken.None));
            failure.Diagnostics.First().Code.ShouldBe("CD02034");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - GeoJSON validity and empty operands retain their distinct results")]
    public async Task Execute_EmptyOrMalformed_ShouldFollowSharedRules()
    {
        await using var engine = DocumentDatabaseEngine.Create("values", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(Create);
        foreach (string name in new[] { "crs", "features", "properties", "geometry" })
        {
            await items.PutAsync(session, name, Encoding.UTF8.GetBytes("{\"p\":{\"type\":\"Point\",\"coordinates\":[0,0],\"" + name + "\":null}}"));
        }
        await items.PutAsync(session, "empty", Encoding.UTF8.GetBytes("{\"p\":" + Empty + "}"));
        await items.PutAsync(session, "valid", """{"p":{"type":"Point","coordinates":[0,0],"vendor":{"crs":1}}}"""u8.ToArray());
        await items.PutAsync(session, "ring", """{"p":{"type":"Polygon","coordinates":[[[0,0],[10,0],[0,10],[0,0]]],"cohesion:reversedRings":[0]}}"""u8.ToArray());

        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT META().id AS id,GEO_DISTANCE(p," + origin +
            ") AS d,GEO_WITHIN(p," + polygon + ") AS w,GEO_INTERSECTS(p," + origin +
            ") AS i,GEO_WITHIN_DISTANCE(p," + origin + ",0) AS n FROM items");
        rows.Count.ShouldBe(7);
        foreach (var row in rows)
        {
            string id = row.GetString(0)!;
            bool valid = id is "valid" or "ring";
            row.GetValue(1).ShouldBe(valid ? (decimal?)0 : null);
            for (int k = 2; k < 5; k++)
            {
                row.IsMissing(k).ShouldBeFalse();
                row.GetValue(k).ShouldBe(valid ? (bool?)true : id == "empty" ? false : null);
            }
        }
        (await IdsAsync(session, select + " WHERE " + within)).ShouldBe(["ring", "valid"]);
        (await IdsAsync(session, select + """ WHERE GEO_INTERSECTS(d.p,{"type":"Point","coordinates":[0,0],"foreign":1e400})"""))
            .ShouldBe(["ring", "valid"]);
        (await IdsAsync(session, select + distance + " LIMIT 3 OFFSET 1")).ShouldBe(["empty", "features", "geometry"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXPLAIN identifies GEO candidates or the exact fallback")]
    [InlineData(" WHERE " + within, "GeoRangeScan", "recheck=exact")]
    [InlineData(" WHERE GEO_INTERSECTS(d.p," + polygon + ") AND d.n=1", "GeoRangeScan", "GEO_INTERSECTS")]
    [InlineData(" WHERE GEO_WITHIN_DISTANCE(d.p," + origin + ",0)", "GeoRangeScan", "GEO_WITHIN_DISTANCE")]
    [InlineData(" WHERE " + within + distance + " ASC LIMIT 4095 OFFSET 1", "GeoNearest", "top_k=4096")]
    [InlineData(" WHERE " + within + " OR d.n=1", "ExactGeo", "mandatory_conjunct")]
    [InlineData(" WHERE SEARCH(d,'blue') AND " + within, "ExactGeo", "full_text_access")]
    [InlineData(" WHERE (SEARCH(d,'blue') OR d.n=1) AND " + within, "GeoRangeScan", "recheck=exact")]
    [InlineData(" WHERE PLANAR_WITHIN_CIRCLE(d.xy,[0,0],1) AND " + within, "ExactGeo", "planar_access")]
    [InlineData(" ORDER BY GEO_DISTANCE(d.p," + polygon + ") LIMIT 1", "ExactGeo", "point_required")]
    [InlineData(" ORDER BY GEO_DISTANCE(d.p,{type:'Point',coordinates:[]}) LIMIT 1", "ExactGeo", "point_required")]
    [InlineData(" ORDER BY GEO_DISTANCE(d.q," + origin + ") LIMIT 1", "ExactGeo", "no_geo_index")]
    [InlineData(" ORDER BY GEO_DISTANCE(d.p,d.q) LIMIT 1", "ExactGeo", "literal_or_parameter")]
    [InlineData(" WHERE GEO_WITHIN_DISTANCE(d.p," + origin + ",1+2)", "ExactGeo", "literal_or_parameter")]
    [InlineData(distance + " DESC LIMIT 2", "ExactGeo", "descending")]
    [InlineData(distance, "ExactGeo", "limit_required")]
    [InlineData(distance + " LIMIT 4096 OFFSET 1", "ExactGeo", "limit_plus_offset")]
    [InlineData(distance + ", d.n LIMIT 1", "ExactGeo", "additional_sort_key")]
    [InlineData(distance + " + 1 LIMIT 1", "ExactGeo", "distance_order_required")]
    public async Task Explain_GeoAccess_ShouldDescribeChoice(string suffix, string name, string reason)
    {
        await using var engine = DocumentDatabaseEngine.Create("plans", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(Create);
        await session.ExecuteAsync("CREATE INDEX words ON items(title) USING FTS");
        await session.ExecuteAsync("CREATE INDEX flat ON items(xy) USING PLANAR");
        await using var plan = (DatabasePlanDescription)await session.ExecuteAsync("EXPLAIN " + select + suffix);
        var nodes = new List<DatabaseRow>();
        await foreach (var row in plan.GetRowsAsync(CancellationToken.None)) { nodes.Add(row); }
        nodes.Single(row => row.GetString(2) == name).GetString(5)!.ShouldContain(reason, Case.Sensitive);
        nodes.Count(row => row.GetString(2) == "ExactGeo").ShouldBe(name == "ExactGeo" ? 1 : 0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - GEO pages have the types of their own rows and the catalog reports only applicable settings")]
    public async Task Execute_GeoNearest_ShouldHaveTheTypesOfThePageAndCatalog()
    {
        await using var engine = DocumentDatabaseEngine.Create("headers", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('z',{p:" + origin +
            ",label:1}),('a',{p:{type:'LineString',coordinates:[[100,0],[120,0]]},label:'two',extra:'far'}),('c',{other:true})");
        await session.ExecuteAsync(Create);
        await session.ExecuteAsync("CREATE INDEX IF NOT EXISTS globe ON items(p) USING GEO");
        var row = (await DocumentSubqueryTests.RowsAsync(session,
            "SELECT INDEX_KIND,MIN,MAX,BITS,DIMENSION,SIMILARITY,ANALYZER,IS_UNIQUE FROM COHESION_SCHEMA.INDEXES")).Single();
        row.GetString(0).ShouldBe("GEO");
        for (int i = 1; i <= 6; i++) { row.GetValue(i).ShouldBeNull(); }
        row.GetBoolean(7).ShouldBeFalse();

        foreach (string placement in new[] { "", " NULLS LAST" })
        {
            string sql = "SELECT d.label,d.extra,d.other FROM items d" + distance + placement + " LIMIT 1";
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql))
            {
                // Without NULLS LAST the document without a point comes first.
                result.Columns.Select(column => column.Type).ShouldBe(placement.Length == 0
                    ? [DatabaseType.Null, DatabaseType.Null, DatabaseType.Boolean] : [DatabaseType.Decimal, DatabaseType.Null, DatabaseType.Null]);
                session.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
            }
            await using var plan = (DatabasePlanDescription)await session.ExecuteAsync("EXPLAIN " + sql);
            var nodes = new List<DatabaseRow>();
            await foreach (var node in plan.GetRowsAsync(CancellationToken.None)) { nodes.Add(node); }
            nodes.Count(n => n.GetString(2) == "GeoNearest").ShouldBe(1);
        }
        await session.ExecuteAsync(Drop);
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
    }
}
