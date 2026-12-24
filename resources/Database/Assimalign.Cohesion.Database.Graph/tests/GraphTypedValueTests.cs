using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphTypedValueTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Vector dimensions survive update, savepoint, delete and rollback")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(1536)]
    [InlineData(2000)]
    [InlineData(16000)]
    public async Task Execute_VectorProperty_ShouldPreserveEveryCoordinate(int dimension)
    {
        await using var engine = GraphDatabaseEngine.Create("vectors", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        var original = Vector(dimension, 17);
        var replacement = Vector(dimension, 41);
        var parameters = new Dictionary<string, object?> { ["v"] = original, ["w"] = replacement, ["pad"] = new string('a', 500) };
        await session.ExecuteAsync("INSERT (:N {pad:$pad,v:$v})", parameters);
        var pages = database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).Count;
        (pages > 0).ShouldBe(dimension >= 2000);
        (await RowsAsync(session, "MATCH (n:N {v:$v}) RETURN n.v", parameters)).Single()[0].ShouldBe(original);

        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync("SAVEPOINT initial");
        await session.ExecuteAsync("MATCH (n:N) SET n.v=$w", parameters);
        (await RowsAsync(session, "MATCH (n:N) RETURN n.v")).Single()[0].ShouldBe(replacement);
        await session.ExecuteAsync("MATCH (n:N) REMOVE n.v");
        (await RowsAsync(session, "MATCH (n:N) RETURN n.v")).Single()[0].ShouldBeNull();
        await session.ExecuteAsync("ROLLBACK TO initial");
        database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(pages);
        (await RowsAsync(session, "MATCH (n:N) RETURN n.v")).Single()[0].ShouldBe(original);
        await session.ExecuteAsync("MATCH (n:N) SET n.v=$w", parameters);
        await session.ExecuteAsync("MATCH (n:N) DELETE n");
        await session.ExecuteAsync("ROLLBACK");

        database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).Count.ShouldBe(pages);
        (await RowsAsync(session, "MATCH (n:N) RETURN n.v")).Single()[0].ShouldBe(original);
        await session.ExecuteAsync("MATCH (n:N) SET n.v=$w", parameters);
        (await RowsAsync(session, "MATCH (n:N) RETURN n.v")).Single()[0].ShouldBe(replacement);
        await session.ExecuteAsync("MATCH (n:N) DELETE n");
        database.Coordinator.RunVersionPurgePass(default);
        database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
        (await RowsAsync(session, "MATCH (n:N) RETURN n")).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Reopen preserves typed declarations and every point reference in a chained relationship")]
    public async Task Open_TypedProperties_ShouldRetainCrsAndValidateDeclarations()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var points = new[]
        {
            GraphPoint.Create(0, 4, 2), GraphPoint.Create(0, 4, 2, 0),
            GraphPoint.Create(4326, -179, 90), GraphPoint.Create(4979, 179, -90, -25),
            GraphPoint.Create(7203, -250, 150), GraphPoint.Create(9157, 9, 8, 7),
        };
        var vector = Vector(16_000, 99);
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("create", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("graph");
                await using var session = await database.CreateSessionAsync();
                await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:N => {k :: INT64, p :: POINT})," +
                    "(:N)-[:R => {v :: VECTOR,p :: POINT}]->(:N)} CLOSED");
                for (int i = 0; i < points.Length; i++)
                {
                    var parameters = new Dictionary<string, object?> { ["p"] = points[i], ["v"] = vector, ["k"] = (long)i };
                    await session.ExecuteAsync("INSERT (:N {p:$p,k:$k})-[:R {v:$v,p:$p}]->(:N)", parameters);
                }
            }
            await using var reopened = GraphDatabaseEngine.Create("read", new() { RootPath = root });
            var recovered = await reopened.OpenDatabaseAsync("graph");
            await using var reader = await recovered.CreateSessionAsync();
            var rows = await RowsAsync(reader, "MATCH (a:N)-[r:R]->(:N) RETURN a.p,r.p,r.v ORDER BY a.k");
            rows.Count.ShouldBe(points.Length);
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i][0].ShouldBe(points[i]);
                rows[i][1].ShouldBe(points[i]);
                rows[i][2].ShouldBe(vector);
            }
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await reader.ExecuteAsync("MATCH ()-[r:R]->() SET r.v=point({x:1,y:2})"));
            failure.Diagnostics.ShouldContain(item => item.Code == "CG03003");
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Point fields, defaults, normalization, equality and ordering")]
    public async Task Execute_PointAndVectorExpressions_ShouldUseValueSemantics()
    {
        await using var engine = GraphDatabaseEngine.Create("expressions", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();

        var fields = await RowsAsync(session, "LET p=point({longitude:181,latitude:-2,height:3}) " +
            "RETURN p,p.x,p.y,p.z,p.longitude,p.latitude,p.height,p.crs,p.srid");
        fields.Single().ShouldBe(new object?[] { GraphPoint.Create(4979, -179, -2, 3), -179d, -2d, 3d, -179d, -2d, 3d, "wgs-84-3d", 4979L });
        (await RowsAsync(session, "RETURN point({x:1,y:2}), point({x:1,y:2,z:3}), point({longitude:1,latitude:2}), " +
            "point({x:1,y:2,crs:'WGS-84'}).z, point({x:1,y:NULL}), vector(NULL)")).Single()
            .ShouldBe(new object?[] { GraphPoint.Create(7203, 1, 2), GraphPoint.Create(9157, 1, 2, 3), GraphPoint.Create(4326, 1, 2), null, null, null });
        (await RowsAsync(session, "LET p=point({x:1,y:2}) RETURN p=point({x:1,y:2}), p=point({longitude:1,latitude:2}), " +
            "p<p, p>=p, vector([1,-2.5])=vector([1.0,-2.5]), vector([1])<>vector([1,0])"))
            .Single().ShouldBe(new object?[] { true, false, null, null, true, true });
        await session.ExecuteAsync("INSERT (:Place {p:point({x:4,y:3})})");
        (await RowsAsync(session, "MATCH (n:Place) WITH n.p AS p RETURN p.x,p.crs ORDER BY p.y"))
            .Single().ShouldBe(new object?[] { 4d, "cartesian" });
        (await RowsAsync(session, "MATCH (n:Place) RETURN n.p AS p ORDER BY p.x"))
            .Single()[0].ShouldBe(GraphPoint.Create(7203, 4, 3));
        var rows = await RowsAsync(session, "FOR x IN [point({x:2,y:1}),point({x:1,y:3}),point({longitude:4,latitude:5})," +
            "vector([1,2]), vector([0,4]), vector([9]), vector([9])] RETURN DISTINCT x ORDER BY x");
        rows.Select(row => row[0]).ShouldBe(new object?[] { DatabaseVector.Create([9]), DatabaseVector.Create([0,4]),
            DatabaseVector.Create([1,2]), GraphPoint.Create(4326,4,5), GraphPoint.Create(7203,1,3), GraphPoint.Create(7203,2,1) });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Invalid coordinates, reference systems and vector predicates carry a diagnostic")]
    [InlineData("point({x:1})")]
    [InlineData("point({x:1,y:2,unknownKey:NULL})")]
    [InlineData("point({x:NULL,y:2,unknownKey:3})")]
    [InlineData("point({x:1,latitude:2})")]
    [InlineData("point({x:1,y:2,crs:'unknown'})")]
    [InlineData("point({x:1,y:2,srid:1234})")]
    [InlineData("point({x:1,y:2,srid:4326,crs:'wgs-84'})")]
    [InlineData("point({x:1,y:2,z:3,crs:'cartesian'})")]
    [InlineData("point({longitude:1,latitude:2,crs:'cartesian'})")]
    [InlineData("point({longitude:1,latitude:91})")]
    [InlineData("point({x:1,y:2}).latitude")]
    [InlineData("vector([])")]
    [InlineData("vector([1,NULL])")]
    [InlineData("vector(['2'])")]
    [InlineData("vector([1e100])")]
    [InlineData("vector([1])<vector([2])")]
    public async Task Execute_InvalidValue_ShouldReportValueError(string expression)
    {
        await using var engine = GraphDatabaseEngine.Create("refusals", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("RETURN " + expression));
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CG02013");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closed graph types admit typed node and edge properties through MERGE and DETACH DELETE")]
    public async Task Execute_ClosedTypes_ShouldValidateBothKinds()
    {
        await using var engine = GraphDatabaseEngine.Create("typed", GraphTextIndexTests.Quiet());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:N => {v :: VECTOR, p :: POINT})," +
            "(:N)-[:R => {v :: VECTOR,p :: POINT}]->(:N)} CLOSED");
        string definition = (string)(await RowsAsync(session, "SHOW CURRENT GRAPH TYPE")).Single()[2]!;
        definition.ShouldContain("POINT", Case.Sensitive);
        definition.ShouldContain("VECTOR", Case.Sensitive);
        var parameters = new Dictionary<string, object?> { ["v"] = Vector(16000, 1), ["p"] = GraphPoint.Create(9157, 1, 2, 3) };
        const string merge = "MERGE (n:N {v:$v,p:$p})-[r:R {p:$p,v:$v}]->(:N) RETURN n.p.z, r.v=$v, r.p=$p";
        for (int i = 0; i < 2; i++)
        { (await RowsAsync(session, merge, parameters)).Single().ShouldBe(new object?[] { 3d, true, true }); }
        await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("MATCH (n:N) SET n.p=vector([1])"));
        (await session.ExecuteAsync("MATCH (n:N) DETACH DELETE n")).AffectedCount.ShouldBe(2);
        database.Coordinator.RunVersionPurgePass(default);
        database.DataStorage.GetOwnerPages(GraphStore.OverflowOwner).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Exact index backfill and writes reject typed keys, text indexes skip them")]
    [InlineData("vector([1])")]
    [InlineData("point({x:1,y:2})")]
    public async Task Execute_ExactIndex_ShouldRefuseUnsupportedKeys(string value)
    {
        await using var engine = GraphDatabaseEngine.Create("index", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync($"INSERT (:N {{v:{value}}})");
        var build = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("CREATE INDEX exact_v FOR (n:N) ON (n.v)"));
        build.Diagnostics.ShouldContain(item => item.Code == "CG03003");
        await session.ExecuteAsync("CREATE TEXT INDEX text_v FOR (n:N) ON (n.v)");
        (await RowsAsync(session, "MATCH (n:N) WHERE n.v CONTAINS 'abc' RETURN n.v")).ShouldBeEmpty();
        await session.ExecuteAsync("MATCH (n:N) SET n.v='abc'");
        await session.ExecuteAsync("CREATE INDEX exact_v FOR (n:N) ON (n.v)");
        var write = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync($"MATCH (n:N) SET n.v={value}"));
        write.Diagnostics.ShouldContain(item => item.Code == "CG03003");
        (await RowsAsync(session, "MATCH (n:N {v:'abc'}) RETURN n.v")).Single()[0].ShouldBe("abc");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Chained reads and writes consume the statement memory grant")]
    public async Task Execute_LowMemory_ShouldRefuseReadingAndWritingAnOverflowValue()
    {
        await using var engine = GraphDatabaseEngine.Create("grant", new());
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        var parameters = new Dictionary<string, object?> { ["v"] = Vector(16000, 2) };
        var limits = new GraphQueryLimits { MemoryBytes = 32_000 };
        const string insert = "INSERT (:N {v:$v})";
        await Refused(insert);
        (await RowsAsync(session, "MATCH (n) RETURN n")).ShouldBeEmpty();
        await session.ExecuteAsync(insert, parameters);
        await Refused("MATCH (n:N) RETURN count(*)");

        async Task Refused(string statement)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync(GraphQueryRequest.FromGql(statement, statement == insert ? parameters : null, limits), CancellationToken.None));
            failure.Diagnostics.ShouldContain(item => item.Code == "CG05020");
        }
    }

    internal static DatabaseVector Vector(int dimension, int seed)
        => DatabaseVector.Create(Enumerable.Range(0, dimension).Select(i => (float)(seed - i)).ToArray());

    internal static async Task<List<object?[]>> RowsAsync(GraphDatabaseSession session, string source,
        IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(source, parameters, CancellationToken.None);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return rows;
    }
}
