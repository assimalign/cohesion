using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Documents.Tests.DocumentPlanarOracle;
using static Assimalign.Cohesion.Database.Documents.Tests.DocumentSearchTests;
using static Assimalign.Cohesion.Database.Documents.Tests.DocumentVectorTests;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentPlanarTests
{
    private const string select = "SELECT META(d).id FROM items d";
    private const string distance = " ORDER BY PLANAR_DISTANCE(d.p,[0,0])";
    private const string nearest = select + distance + " LIMIT 2";

    [Fact(DisplayName = "Cohesion Test [Documents] - Half-open extents reject only well-formed pairs and leave refused statements unchanged")]
    public async Task Write_ExtentEdges_ShouldRefuseAtomically()
    {
        await using var engine = DocumentDatabaseEngine.Create("bounds", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var items = await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('a',{p:[-180,179.99999999999997]})," +
            "('b',{p:[-180.00000000000003,0]}),('c',{p:[180,0,1]}),('d',{p:{x:181,y:0}})");
        // Both pairs have a numeric distance. Only the index imposes the extent.
        (await IdsAsync(session, select + " WHERE PLANAR_DISTANCE(d.p,[0,0]) IS NOT NULL")).ShouldBe(["a", "b"]);
        await RefuseAsync(session, Create, "CD02032");
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
        await session.ExecuteAsync("DELETE FROM items WHERE META().id='b'");
        await session.ExecuteAsync(Create);
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('e',{p:[180,false]}),('f',{p:null}),('g',{})");
        await RefuseAsync(session, "INSERT INTO items (KEY,VALUE) VALUES ('ok',{p:[1,1]}),('bad',{p:[0,180]})", "CD02032");
        await RefuseAsync(session, "UPDATE items SET p=[-180.00000000000003,0] WHERE META().id='a'", "CD02032");
        await RefuseAsync(session, "UPSERT INTO items (KEY,VALUE) VALUES ('c',{p:[180,-180]})", "CD02032");
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await items.PutAsync(session, "a", """{"p":[0,-180.00000000000003]}"""u8.ToArray()));
        error.Diagnostics.First().Code.ShouldBe("CD02032");
        (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_BOX(d.p,[-180,179],[180,180])")).ShouldBe(["a"]);
        (await IdsAsync(session, select + distance + " LIMIT 10")).ShouldBe(["c", "d", "e", "f", "g", "a"]);
        (await IdsAsync(session, select + " WHERE PLANAR_DISTANCE(d.p,[0,0]) IS NULL")).ShouldBe(["c", "d", "e", "f", "g"]);
        (await items.GetAsync(session, "ok")).ShouldBeNull();
        (await items.GetAsync(session, "bad")).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Closed box, circle and polygon edges include corners, vertices and tangencies")]
    public async Task Execute_ShapeBoundary_ShouldIncludeEdgesAndRejectFalsePositives()
    {
        await using var engine = DocumentDatabaseEngine.Create("shapes", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{p:[0,0]}),('b',{p:[3,4]}),('c',{p:[0,5]})," +
            "('d',{p:[5,0]}),('e',{p:[5,5]}),('f',{p:[5.000000000000001,0]}),('g',{p:[-1,-1]}),('z',{})");
        for (int pass = 0; pass < 3; pass++)
        {
            if (pass == 1) { await session.ExecuteAsync(Create); }
            if (pass == 2) { await session.ExecuteAsync("DROP INDEX points ON items"); await session.ExecuteAsync(Custom); }
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_BOX(d.p,[0,0],[5,5])")).ShouldBe(["a","b","c","d","e"]);
            (session.LastQueryIndexEntriesRead > 0).ShouldBe(pass != 0);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_CIRCLE(d.p,[0,0],5)")).ShouldBe(["a","b","c","d","g"]);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_POLYGON(d.p,[[0,0],[5,0],[0,5]])")).ShouldBe(["a","c","d"]);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_BOX(d.p,[0,0],[0,0])")).ShouldBe(["a"]);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_BOX(d.p,[0,0],[0,5])")).ShouldBe(["a","c"]);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_CIRCLE(d.p,[0,0],0)")).ShouldBe(["a"]);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_CIRCLE(d.p,[-200,0],200)")).ShouldBe(["a","g"]);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_BOX(d.p,[-500,-500],[500,500])")).Length.ShouldBe(7);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_BOX(d.p,[0,0],[5,5]) OR d.p IS MISSING")).ShouldBe(["a","b","c","d","e","z"]);
        }
        await session.ExecuteAsync("UPDATE items SET p=[6,0] WHERE PLANAR_WITHIN_BOX(p,[0,0],[0,0])");
        session.LastQueryIndexEntriesRead.ShouldBeGreaterThan(0);
        await session.ExecuteAsync("DELETE FROM items WHERE PLANAR_WITHIN_CIRCLE(p,[6,0],0)");
        (await IdsAsync(session, select)).ShouldNotContain("a");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Invalid constant shapes refuse on empty inputs")]
    [InlineData("PLANAR_WITHIN_BOX(p,[0,0],[1])")]
    [InlineData("PLANAR_WITHIN_CIRCLE(p,[1,2],-1)")]
    [InlineData("PLANAR_WITHIN_CIRCLE(p,[1,2],null)")]
    [InlineData("PLANAR_WITHIN_POLYGON(p,[[1,1],[2,2]])")]
    [InlineData("PLANAR_WITHIN_POLYGON(p,[[0,0],[2,2],[0,2],[2,0]])")]
    [InlineData("PLANAR_DISTANCE(p,[true,0])")]
    [InlineData("PLANAR_DISTANCE(p,null)")]
    [InlineData("PLANAR_DISTANCE(p,{x:1,y:2})")]
    public async Task Execute_BadShape_ShouldRefuse(string call)
    {
        await using var engine = DocumentDatabaseEngine.Create("invalid", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await RefuseAsync(session, $"SELECT {call} FROM items", "CD02033");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Malformed point parameters fail before reserving a polygon workspace")]
    public async Task Execute_InvalidPointParameter_ShouldRefuseBeforeMaterializing()
    {
        await using var engine = DocumentDatabaseEngine.Create("invalid-parameter", new() { StatementMemoryBudget = 64 * 1024 });
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        foreach (string source in new[] { "[1e400,0]", "[" + string.Join(',', Enumerable.Repeat(0, 1000)) + "]" })
        {
            using var json = JsonDocument.Parse(source);
            var parameters = new Dictionary<string, object?> { ["q"] = json.RootElement };
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("SELECT PLANAR_DISTANCE(p,@q) FROM items", parameters, CancellationToken.None));
            failure.Diagnostics.First().Code.ShouldBe("CD02033");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Filter inside nearest fills OFFSET pages through duplicate points and NULL ties")]
    public async Task Execute_FilteredNearest_ShouldFillBeforeOffset()
    {
        await using var engine = DocumentDatabaseEngine.Create("fill", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('z',{p:[3,4],n:1}),('y',{p:[0,5],n:1})," +
            "('b',{p:[3,4],n:1}),('a',{p:[5,0],n:1}),('s',{p:[0,0],n:0}),('t',{p:[1,1],n:0}),('u',{p:[2,0],n:0})," +
            "('v',{p:[0,2],n:0}),('w',{p:[0,3],n:0}),('q',{n:1}),('r',{p:[3],n:1})");
        await session.ExecuteAsync(Create);
        for (int phase = 0; phase < 2; phase++)
        {
            (await IdsAsync(session, nearest)).ShouldBe(["q","r"]);
            (session.LastQueryIndexEntriesRead > 0).ShouldBe(phase == 0);
            (await IdsAsync(session, select + " WHERE d.n=1" + distance + " LIMIT 3 OFFSET 1")).ShouldBe(["r","a","b"]);
            (await IdsAsync(session, select + " WHERE d.n=1" + distance + " NULLS LAST LIMIT 3 OFFSET 3")).ShouldBe(["z","q","r"]);
            (await IdsAsync(session, select + " WHERE d.n=1 AND PLANAR_WITHIN_CIRCLE(d.p,[0,0],5)" + distance +
                " LIMIT 2 OFFSET 1")).ShouldBe(["b","y"]);
            if (phase == 0) { await session.ExecuteAsync("DROP INDEX points ON items"); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Nearest pages have the column types of their own rows")]
    public async Task Execute_DynamicProjection_ShouldHaveTheTypesOfThePage()
    {
        await using var engine = DocumentDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES " +
            "('a',{p:[0,0],label:1}),('b',{p:[111,0],label:'two',extra:'far'}),('c',{other:true})");
        for (int phase = 0; phase < 2; phase++)
        {
            if (phase == 1) { await session.ExecuteAsync(Create); }
            foreach (string placement in new[] { "", " NULLS LAST" })
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                    "SELECT d.label,d.extra,d.other FROM items d" + distance + placement + " LIMIT 1");
                // Without NULLS LAST the document without a point comes first.
                result.Columns.Select(column => column.Type).ShouldBe(placement.Length == 0
                    ? [DatabaseType.Null, DatabaseType.Null, DatabaseType.Boolean] : [DatabaseType.Decimal, DatabaseType.Null, DatabaseType.Null]);
                (session.LastQueryIndexEntriesRead > 0).ShouldBe(phase == 1);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Rounded distance ties use ordinal ID across cells at both resolution limits")]
    [InlineData(1)]
    [InlineData(30)]
    public async Task Execute_RoundedTie_ShouldAgreeWithExactOrder(int bits)
    {
        await using var engine = DocumentDatabaseEngine.Create("ties", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES " +
            "('z',{p:[1e-15,0],q:[1e-15,0]}),('a',{p:[-1e-15,2e-23],q:[0,0]})");
        // The two binary distances differ by less than a decimal unit at scale 28.
        const decimal expected = 1e-15m;
        for (int phase = 0; phase < 2; phase++)
        {
            if (phase == 1) { await session.ExecuteAsync(Create + $" WITH {{\"min\":-1.25,\"max\":1.25,\"bits\":{bits}}}"); }
            var full = await DocumentSubqueryTests.RowsAsync(session,
                "SELECT META(d).id AS id, PLANAR_DISTANCE(d.p,[0,0]) AS dist FROM items d" + distance);
            full.Select(row => (row.GetString(0), (decimal)row.GetValue(1)!)).ShouldBe([("a", expected), ("z", expected)]);
            (await IdsAsync(session, select + distance + " LIMIT 1")).ShouldBe(["a"], $"phase={phase}");
            (session.LastQueryIndexEntriesRead > 0).ShouldBe(phase == 1);
            var rows = await DocumentSubqueryTests.RowsAsync(session,
                "SELECT META(d).id AS id, PLANAR_DISTANCE(d.p,[0,0]) AS dist FROM items d ORDER BY dist LIMIT 1 OFFSET 1");
            rows.Single().GetString(0).ShouldBe("z");
            rows.Single().GetValue(1).ShouldBe(expected);
            (await IdsAsync(session, select + " WHERE PLANAR_WITHIN_CIRCLE(d.p,d.q,0)")).ShouldBe(["z"]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXPLAIN names the spatial access or the reason for exact evaluation")]
    [InlineData(" WHERE " + Box, "PlanarRangeScan", "recheck=exact")]
    [InlineData(" WHERE " + Circle + distance + " ASC LIMIT 4095 OFFSET 1", "PlanarNearest", "top_k=4096")]
    [InlineData(" WHERE " + Box + " OR d.n=1", "ExactPlanar", "mandatory_conjunct")]
    [InlineData(" ORDER BY PLANAR_DISTANCE(d.p,[0,0]) + 1 LIMIT 1", "ExactPlanar", "distance_order_required")]
    [InlineData(distance + " DESC LIMIT 2", "ExactPlanar", "descending")]
    [InlineData(distance, "ExactPlanar", "limit_required")]
    [InlineData(distance + " LIMIT 4096 OFFSET 1", "ExactPlanar", "limit_plus_offset")]
    [InlineData(" ORDER BY PLANAR_DISTANCE(d.q,[0,0]) LIMIT 1", "ExactPlanar", "no_planar_index")]
    [InlineData(" ORDER BY PLANAR_DISTANCE(d.p,d.q) LIMIT 1", "ExactPlanar", "literal_or_parameter")]
    [InlineData(" ORDER BY PLANAR_DISTANCE(d.p,[200,0]) LIMIT 1", "ExactPlanar", "origin_outside")]
    public async Task Explain_PlanarAccess_ShouldDescribeChoice(string suffix, string name, string reason)
    {
        await using var engine = DocumentDatabaseEngine.Create("plans", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(Create);
        await using var plan = (DatabasePlanDescription)await session.ExecuteAsync("EXPLAIN " + select + suffix);
        var nodes = new List<DatabaseRow>();
        await foreach (var row in plan.GetRowsAsync(CancellationToken.None)) { nodes.Add(row); }
        nodes.Single(row => row.GetString(2) == name).GetString(5)!.ShouldContain(reason, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Old snapshots and both rollback paths preserve the cell and NULL postings")]
    public async Task Write_ReplaceDeleteAndRollback_ShouldUndoPlanarVersions()
    {
        await using var engine = DocumentDatabaseEngine.Create("versions", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync(Create);
        await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{p:[1,0]}),('b',{p:[2,0]}),('c',{p:[3,0]})");
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await IdsAsync(reader, nearest)).ShouldBe(["a","b"]);
        for (int pass = 0; pass < 2; pass++)
        {
            await using var transaction = await writer.BeginTransactionAsync();
            await writer.ExecuteAsync("SAVEPOINT keep");
            await ChangeAsync();
            (await PostingsAsync(transaction.Context.Snapshot)).ShouldBe(["a","c","d"]);
            (await IdsAsync(writer, nearest)).ShouldBe(["d","c"]);
            await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT keep");
            (await PostingsAsync(transaction.Context.Snapshot)).ShouldBe(["a","b","c"]);
            (await IdsAsync(writer, nearest)).ShouldBe(["a","b"]);
            await ChangeAsync();
            if (pass == 0) { await transaction.RollbackAsync(); }
            else { await transaction.CommitAsync(); }
            database.Coordinator.RunVersionPurgePass(CancellationToken.None);
            (await IdsAsync(reader, nearest)).ShouldBe(["a","b"]);
            (await IdsAsync(writer, nearest)).ShouldBe(pass == 0 ? ["a","b"] : ["d","c"]);
        }

        await writer.ExecuteAsync("DROP INDEX points ON items");
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        database.DataStorage.GetIndexOwners(0).Count.ShouldBe(1);
        (await PostingsAsync(pin.Context.Snapshot)).ShouldBe(["a","b","c"]);
        await pin.CommitAsync();
        for (int i = 0; i < 8; i++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();

        async Task ChangeAsync()
        {
            await writer.ExecuteAsync("UPDATE items SET p=[9,0] WHERE META().id='a'");
            await writer.ExecuteAsync("DELETE FROM items WHERE META().id='b'");
            await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('d',{})");
        }

        async Task<string[]> PostingsAsync(TransactionSnapshot snapshot)
        {
            var collection = database.Catalog.FindCollection("items", snapshot)!.Value;
            var index = database.Catalog.GetIndexes(collection.Id, snapshot).Single();
            var ids = new List<string>();
            await using var cursor = database.Catalog.ResolveIndex(index).OpenCursor(snapshot, IndexKeyRange.All);
            while (await cursor.MoveNextAsync(CancellationToken.None))
            {
                var entry = database.Catalog.PostingDocument(collection.Id, cursor.CurrentEntryReference, snapshot);
                ids.Add(entry.ShouldNotBeNull().Id);
            }
            return ids.Order(StringComparer.Ordinal).ToArray();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Planar definitions report options and inherit collection ownership")]
    public async Task Create_PlanarIndex_ShouldUseCollectionAuthority()
    {
        await using var engine = DocumentDatabaseEngine.Create("ownership", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(Custom);

        var row = (await DocumentSubqueryTests.RowsAsync(session,
            "SELECT INDEX_KIND, MIN, MAX, BITS, ANALYZER, IS_UNIQUE FROM COHESION_SCHEMA.INDEXES")).Single();
        row.GetString(0).ShouldBe("PLANAR");
        row.GetInt32(1).ShouldBe(-128);
        row.GetInt32(2).ShouldBe(128);
        row.GetInt32(3).ShouldBe(4);
        row.GetValue(4).ShouldBeNull();
        row.GetBoolean(5).ShouldBeFalse();
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP"))
            .Single().GetString(0).ShouldBe("Adhoc");

        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var collection = database.Catalog.FindCollection("items", context.Snapshot)!.Value;
        await database.Catalog.SaveCollectionAsync(collection with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "model" }, context);
        await database.Coordinator.CommitAsync(context);
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync("DROP INDEX points ON items"));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync(Create.Replace(" points ", " more ")));
    }

}
