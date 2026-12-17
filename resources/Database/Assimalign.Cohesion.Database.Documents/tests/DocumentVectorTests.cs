using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentVectorTests
{
    private const string create = "CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}";
    private const string distance = "ANN_DISTANCE(d.v,[0,0],'L2')";
    private const string nearest = "SELECT META(d).id AS id FROM items d ORDER BY " + distance + " LIMIT 2";

    [Fact(DisplayName = "Cohesion Test [Documents] - Exact and approximate calls use the same narrowed coordinates, signs and NULLs")]
    public async Task Execute_VectorCalls_ShouldUseFloatCoordinates()
    {
        await using var engine = DocumentDatabaseEngine.Create("metrics", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{v:[1,2],s:'junk'})");
        var row = (await DocumentSubqueryTests.RowsAsync(session,
            "SELECT VECTOR_DISTANCE(v,[3,4],\"DOT\") AS a, KNN_DISTANCE([1,0],[-1,0],'cosine') AS b, " +
            "ANN_DISTANCE([16777217],[16777216],'L2') AS c, APPROX_VECTOR_DISTANCE(v,[4,6],'L2_SQUARED') AS d, " +
            "VECTOR_DISTANCE(v,[1],'L2') AS e, KNN_DISTANCE(absent,v,'DOT') AS f, ANN_DISTANCE(s,v,'DOT') AS g, " +
            "VECTOR_DISTANCE([0,0],v,'COSINE') AS h, VECTOR_DISTANCE([true],v,'DOT') AS j, " +
            "VECTOR_DISTANCE([1e99],[1],'L2') AS big FROM items")).Single();

        row.GetValue(0).ShouldBe(-11m);
        row.GetValue(1).ShouldBe(2m);
        row.GetValue(2).ShouldBe(0m);
        row.GetValue(3).ShouldBe(25m);
        for (int i = 4; i < 10; i++) { row.IsMissing(i).ShouldBeFalse(); row.GetValue(i).ShouldBeNull(); }
        using var huge = JsonDocument.Parse("[1e99]");
        var parameters = new Dictionary<string, object?> { ["q"] = huge.RootElement };
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT VECTOR_DISTANCE(@q,[1],'DOT') FROM items", parameters, CancellationToken.None);
        await foreach (var item in result.GetRowsAsync(CancellationToken.None)) { item.GetValue(0).ShouldBeNull(); }
        await DocumentSearchTests.RefuseAsync(session, "SELECT KNN_DISTANCE('AACAPw==',[1],'DOT') FROM items", "CD02008");
        await DocumentSearchTests.RefuseAsync(session, "SELECT ANN_DISTANCE(v,'AACAPw==','DOT') FROM items", "CD02008");
        await DocumentSearchTests.RefuseAsync(session, "SELECT VECTOR_DISTANCE(v,v,'L1') FROM items", "CD02029");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - EXPLAIN names the selected graph or the exact fallback reason")]
    [InlineData("ANN_DISTANCE(d.v,[0,0],\"l2\") ASC LIMIT 1 OFFSET 2", "HnswScan", "ef_search=200")]
    [InlineData("APPROX_VECTOR_DISTANCE(d.v,[1,-2],'EUCLIDEAN') ASC LIMIT 4096", "HnswScan", "ef_search=4096")]
    [InlineData("ANN_DISTANCE(d.v,[0,0],'L2') DESC LIMIT 1", "ExactVectorDistance", "descending")]
    [InlineData("ANN_DISTANCE(d.v,[0],'L2') LIMIT 1", "ExactVectorDistance", "dimension_mismatch")]
    [InlineData("ANN_DISTANCE(d.v,[0,0],'L2_SQUARED') LIMIT 1", "ExactVectorDistance", "metric_mismatch")]
    [InlineData("ANN_DISTANCE(d.z,[0,0],'L2') LIMIT 1", "ExactVectorDistance", "no_vector_index")]
    [InlineData("d.a, ANN_DISTANCE(d.v,[0,0],'L2') LIMIT 1", "ExactVectorDistance", "preceding_sort_key")]
    [InlineData("KNN_DISTANCE(d.v,[0,0],'L2') LIMIT 1", "ExactVectorDistance", "exact_function")]
    [InlineData("ANN_DISTANCE(d.v,[0,0],'L2') LIMIT 4096 OFFSET 1", "ExactVectorDistance", "limit_plus_offset")]
    [InlineData("ANN_DISTANCE(d.v,[0,0],'L2')", "ExactVectorDistance", "limit_required")]
    public async Task Explain_VectorOrdering_ShouldStateAccess(string order, string operation, string detail)
    {
        await using var engine = DocumentDatabaseEngine.Create("plans", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync(create);

        await using var plan = (DatabasePlanDescription)await session.ExecuteAsync("EXPLAIN SELECT * FROM items d ORDER BY " + order);
        var nodes = new List<DatabaseRow>();
        await foreach (var row in plan.GetRowsAsync(CancellationToken.None)) { nodes.Add(row); }
        var node = nodes.Single(row => row.GetString(2) == operation);
        node.GetString(5)!.ShouldContain(detail, Case.Sensitive);
        if (operation == "HnswScan") { node.GetString(4).ShouldBe("ix"); }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Vector pages preserve invalid rows, ties and explicit null placement across DROP")]
    public async Task Execute_NullDistances_ShouldKeepExactPositions()
    {
        await using var engine = DocumentDatabaseEngine.Create("mixed", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('z',{v:[1,0]}),('a',{v:[0,1]}),('b',{}),('c',{v:null})," +
            "('d',{v:[1]}),('e',{v:[1,'x']}),('f',{v:[2,1]}),('g',{v:'text'})");
        await session.ExecuteAsync(create);
        await session.ExecuteAsync("CREATE VECTOR INDEX IF NOT EXISTS ix ON items (v VECTOR) WITH {\"dimension\":2}");
        for (int phase = 0; phase < 2; phase++)
        {
            (await IdsAsync(session, nearest)).ShouldBe(["b","c"]);
            var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT META(d).id AS id," + distance +
                " AS dist FROM items d ORDER BY dist LIMIT 5 OFFSET 1");
            rows.Select(row => row.GetString(0)).ShouldBe(["c","d","e","g","a"]);
            for (int i = 0; i < 4; i++) { rows[i].GetValue(1).ShouldBeNull(); }
            rows[4].GetValue(1).ShouldBe(1m);
            (session.LastQueryIndexEntriesRead > 0).ShouldBe(phase == 0);
            (await IdsAsync(session, "SELECT META(d).id FROM items d ORDER BY " + distance +
                " NULLS LAST, META(d).id DESC LIMIT 4")).ShouldBe(["z","a","f","g"]);
            (await IdsAsync(session, "SELECT META(d).id FROM items d ORDER BY " + distance +
                " NULLS LAST LIMIT 2")).ShouldBe(["a","z"]);
            if (phase == 0) { await session.ExecuteAsync("DROP INDEX ix ON items"); }
        }
        await session.ExecuteAsync("DROP VECTOR INDEX IF EXISTS ix ON items");
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Selective filters resume across batches and exact completion handles a short exploration")]
    public async Task Execute_FilteredPage_ShouldFillBeforeOffset()
    {
        await using var engine = DocumentDatabaseEngine.Create("filter", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        var collection = await session.CreateCollectionAsync("items");
        for (int i = 0; i < 320; i++)
        {
            await collection.PutAsync(session, i.ToString("D3"), Encoding.UTF8.GetBytes($"{{\"v\":[{i},0],\"n\":{i}}}"));
        }
        await session.ExecuteAsync(create);
        const string page = "SELECT META(d).id FROM items d WHERE d.n >= 300 ORDER BY " + distance + " LIMIT 10 OFFSET 5";
        (await IdsAsync(session, page)).ShouldBe(Enumerable.Range(305, 10).Select(i => i.ToString()));
        session.LastQueryIndexEntriesRead.ShouldBeGreaterThan(300);
        (await IdsAsync(session, "SELECT META(d).id FROM items d WHERE d.n >= 318 ORDER BY " + distance + " LIMIT 10"))
            .ShouldBe(["318","319"]);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Old snapshots and both rollback paths preserve the graph and null tree")]
    public async Task Write_ReplaceDeleteAndRollback_ShouldUndoGraphVersions()
    {
        await using var engine = DocumentDatabaseEngine.Create("versions", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db");
        await using var writer = await database.CreateSessionAsync();
        await using var reader = await database.CreateSessionAsync();
        await writer.CreateCollectionAsync("items");
        await writer.ExecuteAsync(create);
        await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{v:[1,0]}),('b',{v:[2,0]}),('c',{v:[3,0]})");
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
        (await IdsAsync(reader, nearest)).ShouldBe(["a","b"]);
        for (int pass = 0; pass < 2; pass++)
        {
            await using var transaction = await writer.BeginTransactionAsync();
            await writer.ExecuteAsync("SAVEPOINT keep");
            await ChangeAsync();
            Distances(transaction.Context.Snapshot).ShouldBe([3d,9d]);
            (await IdsAsync(writer, nearest)).ShouldBe(["d","c"]);
            await writer.ExecuteAsync("ROLLBACK TO SAVEPOINT keep");
            Distances(transaction.Context.Snapshot).ShouldBe([1d,2d,3d]);
            (await IdsAsync(writer, nearest)).ShouldBe(["a","b"]);
            await ChangeAsync();
            if (pass == 0) { await transaction.RollbackAsync(); }
            else { await transaction.CommitAsync(); }
            database.Coordinator.RunVersionPurgePass(CancellationToken.None);
            (await IdsAsync(reader, nearest)).ShouldBe(["a","b"]);
            (await IdsAsync(writer, nearest)).ShouldBe(pass == 0 ? ["a","b"] : ["d","c"]);
        }

        await writer.ExecuteAsync("DROP VECTOR INDEX ix ON items");
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        database.DataStorage.GetIndexOwners(0).Count.ShouldBe(2);
        Distances(pin.Context.Snapshot).ShouldBe([1d,2d,3d]);
        await pin.CommitAsync();
        for (int i = 0; i < 8; i++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();

        async Task ChangeAsync()
        {
            await writer.ExecuteAsync("UPDATE items SET v=[9,0] WHERE META().id='a'");
            await writer.ExecuteAsync("DELETE FROM items WHERE META().id='b'");
            await writer.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('d',{})");
        }

        double[] Distances(TransactionSnapshot snapshot)
        {
            var collection = database.Catalog.FindCollection("items", snapshot)!.Value;
            var index = database.Catalog.GetIndexes(collection.Id, snapshot).Single();
            return database.Catalog.ResolveGraph(index).Search(snapshot, DatabaseVector.Create([0f, 0f]), 10)
                .ToArray().Select(match => match.Distance).ToArray();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Vector definitions report options and inherit collection ownership")]
    public async Task Create_VectorIndex_ShouldUseCollectionAuthority()
    {
        await using var engine = DocumentDatabaseEngine.Create("ownership", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.CreateCollectionAsync("items");
        await session.ExecuteAsync("CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {\"dimension\":2}");

        var row = (await DocumentSubqueryTests.RowsAsync(session,
            "SELECT INDEX_KIND, DIMENSION, SIMILARITY, ANALYZER, IS_UNIQUE FROM COHESION_SCHEMA.INDEXES")).Single();
        row.GetString(0).ShouldBe("VECTOR");
        row.GetInt32(1).ShouldBe(2);
        row.GetString(2).ShouldBe("L2_SQUARED");
        row.GetValue(3).ShouldBeNull();
        row.GetBoolean(4).ShouldBeFalse();
        (await DocumentSubqueryTests.RowsAsync(session, "SELECT OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP"))
            .Single().GetString(0).ShouldBe("Adhoc");

        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        var collection = database.Catalog.FindCollection("items", context.Snapshot)!.Value;
        await database.Catalog.SaveCollectionAsync(collection with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "model" }, context);
        await database.Coordinator.CommitAsync(context);
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync("DROP VECTOR INDEX ix ON items"));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.ExecuteAsync(create.Replace(" ix ", " more ")));
    }

    internal static async Task<string[]> IdsAsync(DocumentDatabaseSession session, string query)
        => (await DocumentSubqueryTests.RowsAsync(session, query)).Select(row => row.GetString(0)!).ToArray();
}
