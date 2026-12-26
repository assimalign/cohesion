using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPredicateExecutionTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlSpatialIndexTests
{
    private const string create = "CREATE TABLE t(id INT, g GEOMETRY(GEOMETRY,0))";
    private const string bounds = " WITH (xmin=-10,ymin=-10,xmax=10,ymax=10)";
    private const string ddl = "CREATE INDEX ix ON t USING SPATIAL(g)" + bounds;
    private const string search = "SELECT id FROM t WHERE ST_Intersects(g,ST_Point(0,0)) ORDER BY id";

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial method validates the declared type and all four bounds")]
    public async Task CreateIndex_SpatialColumn_ShouldResolveExtentAndDomain()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-ddl", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, "CREATE DOMAIN pt AS geometry(point,4326)");
        await ExecuteAsync(session, "CREATE DOMAIN globe AS geography");
        await ExecuteAsync(session, "CREATE TABLE t(id INT,g GEOMETRY(GEOMETRY,0),p pt,e globe,u geometry,v geometry(point),x geometry(geometry,3857))");
        await RefuseAsync(session, "CREATE INDEX bad ON t USING SPATIAL(id)", "CS05111");
        await RefuseAsync(session, "CREATE INDEX bad ON t USING SPATIAL(u)" + bounds, "CS05112");
        await RefuseAsync(session, "CREATE INDEX bad ON t USING SPATIAL(v)", "CS05112");
        await RefuseAsync(session, "CREATE INDEX bad ON t USING SPATIAL(g)", "CS05113");
        await RefuseAsync(session, "CREATE INDEX bad ON t USING SPATIAL(x)", "CS05113");
        await RefuseAsync(session, "CREATE INDEX bad ON t USING SPATIAL(e)" + bounds, "CS05113");
        await ExecuteAsync(session, ddl);
        await ExecuteAsync(session, "CREATE INDEX ip ON t USING SPATIAL(p)");
        await ExecuteAsync(session, "CREATE INDEX ie ON t USING SPATIAL(e)");
        await ExecuteAsync(session, "CREATE INDEX IF NOT EXISTS ip ON t USING SPATIAL(p)" + bounds);
        (await RowsAsync(session, """
            SELECT direction,null_placement FROM cohesion_schema.indexes WHERE table_name='t' ORDER BY index_name
            """)).ShouldBe([["SPATIAL",null],["SPATIAL (-180 -90, 180 90)",null],["SPATIAL (-10 -10, 10 10)",null]]);
        await RefuseAsync(session, "DROP DOMAIN pt", "CS03302");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,NULL,'POINT(1 1)','POINT(1 1)',NULL,NULL,NULL)");
        (await RowsAsync(session, "SELECT id FROM t WHERE ST_DWithin(p,ST_Point(1,1,4326),0)")).ShouldBe([[1]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ip");
        (await RowsAsync(session, "SELECT id FROM t WHERE ST_DWithin(e,geography 'POINT(1 1)',0)")).ShouldBe([[1]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ie");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Format 52 pins stored spatial dictionary keys across build and DML")]
    public async Task CreateIndex_KnownShapes_ShouldStoreExactCellIds()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-keys", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await CheckAsync("POINT (5 8)", false,
            [1169867994949563151UL]);
        await CheckAsync("LINESTRING(179 2,-179 3)", false,
            [7300985906851217408UL, 7301126644339572736UL, 7301161828711661568UL,
             7301249789641883648UL, 7301337750572105728UL, 7301372934944194560UL,
             8839510537365618688UL, 8839651274853974016UL, 8839792012342329344UL,
             8839915157644640256UL]);
        await CheckAsync("POLYGON((-135 80,-45 80,45 80,135 80,-135 80))", false,
            [4991114287033352192UL, 4993366086847037440UL, 4995617886660722688UL,
             4997869686474407936UL, 5760103923406864384UL, 5769111122661605376UL,
             6531345359594061824UL, 6533597159407747072UL, 6535848959221432320UL,
             6538100759035117568UL]);
        await CheckAsync("MULTIPOLYGON(((1 1,2 1,2 2,1 1)),((20 20,21 20,21 21,20 20)))", false,
            [1153273348327735296UL, 1153977035769511936UL, 1154051802560200704UL,
             1154821460699643904UL, 1243063865898434560UL, 1243486078363500544UL,
             1243626815851855872UL, 1254745077431926784UL, 1254885814920282112UL,
             1255026552408637440UL]);
        await CheckAsync("POLYGON((-3 -4,3 -4,3 4,-3 4,-3 -4))", true,
            [306244774661193728UL, 342273571680157696UL, 378302368699121664UL,
             414331165718085632UL, 1080863910568919040UL, 1224979098644774912UL,
             1891511843495608320UL, 1927540640514572288UL, 1963569437533536256UL,
             1999598234552500224UL]);

        async Task CheckAsync(string wkt, bool planar, ulong[] expected)
        {
            await ExecuteAsync(session, "CREATE TABLE t(g " + (planar ? "geometry(geometry,4326)" : "geography") + ")");
            await ExecuteAsync(session, $"INSERT INTO t VALUES('{wkt}'),(NULL),('POINT EMPTY')");
            await ExecuteAsync(session, "CREATE INDEX ix ON t USING SPATIAL(g)" + (planar ? bounds : ""));
            (await KeysAsync(db, session)).ShouldBe([.. expected, ulong.MaxValue - 1, ulong.MaxValue]);
            await ExecuteAsync(session, "DELETE FROM t");
            (await KeysAsync(db, session)).ShouldBeEmpty();
            await ExecuteAsync(session, $"INSERT INTO t VALUES('{wkt}')");
            (await KeysAsync(db, session)).ShouldBe(expected);
            await ExecuteAsync(session, "DROP TABLE t");
        }
    }

    private static async Task<List<ulong>> KeysAsync(SqlDatabase db, SqlDatabaseSession session)
    {
        db.IndexManager.TryGetPosting(db.Catalog.Tables.Single().ObjectId, "ix", out var posting).ShouldBeTrue();
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var keys = new List<ulong>();
        foreach (var term in posting.EnumerateTerms(IndexKeyRange.All))
        {
            await using var cursor = posting.OpenCursor(transaction.Context.Snapshot, term);
            while (await cursor.MoveNextAsync(CancellationToken.None))
            { keys.Add(BinaryPrimitives.ReadUInt64BigEndian(term.Encoded.Span)); }
        }
        await transaction.CommitAsync(CancellationToken.None);
        return keys;
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial candidates recheck WHERE and only read overflow for an escaping region")]
    public async Task Select_SpatialScan_ShouldRecheckAndReportOverflow()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-plans", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, """
            INSERT INTO t VALUES (1,'LINESTRING(-5 -5,5 5)'),(2,'POINT(0 0)'),
                (3,'POINT(12 3)'),(4,'POINT(10 3)'),(5,'LINESTRING(-15 0,12 0)')
            """);
        await ExecuteAsync(session, ddl);
        (await RowsAsync(session, "SELECT id FROM t WHERE ST_Intersects(g,ST_Point(0,1))")).ShouldBeEmpty();
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
        (await RowsAsync(session, "SELECT id FROM t WHERE id=2 AND ST_Intersects(g,ST_Point(0,0))")).ShouldBe([[2]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
        (await RowsAsync(session, "SELECT id FROM t WHERE ST_Intersects(g,ST_Point(12,3))")).ShouldBe([[3]]);
        await ExplainAsync("ANALYZE SELECT id FROM t WHERE ST_DWithin(g,ST_Point(7,3),3)", "overflow_candidates=0");
        await ExplainAsync("ANALYZE SELECT id FROM t WHERE ST_DWithin(g,ST_Point(7,3),5)", "overflow_candidates=2");
        await ExplainAsync("SELECT id FROM t WHERE ST_DWithin(g,ST_Point(0,0),1000)", "whole domain");
        await ExplainAsync("SELECT id FROM t WHERE ST_Intersects(g,ST_Point(3,4,1))", "SRID");
        await ExplainAsync("SELECT id FROM t WHERE ST_DWithin(g,ST_Point(3,4),-1)", "distance");
        await ExplainAsync("SELECT id FROM t WHERE ST_Intersects(g,ST_Point(1,1)) OR id=3", "SPATIAL unused");
        await ExplainAsync("SELECT id FROM t ORDER BY g <-> ST_Point(1,1) LIMIT 2", "NEAREST unused: too few rows for this LIMIT");
        await ExplainAsync("SELECT id FROM t ORDER BY id", "SPATIAL unused: no eligible spatial filter on this scan");

        async Task ExplainAsync(string sql, string detail)
        {
            var plan = await RowsAsync(session, "EXPLAIN " + sql);
            plan.ShouldContain(row => (row[5] as string ?? "").Contains(detail, StringComparison.Ordinal), sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial postings tombstone old versions and roll back late statement failures")]
    public async Task Update_Postings_ShouldPreserveSnapshotsAndUndo()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-writes", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var writer = await db.CreateSessionAsync();
        await using var reader = await db.CreateSessionAsync();
        await ExecuteAsync(writer, create);
        await ExecuteAsync(writer, "INSERT INTO t VALUES(1,'POINT(0 0)')");
        await using var before = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ExecuteAsync(writer, ddl);
        (await RowsAsync(reader, search)).ShouldBe([[1]]);
        reader.LastStatementMetrics!.AccessPath.ShouldBe("scan");
        await before.CommitAsync(CancellationToken.None);
        var original = await KeysAsync(db, writer);
        original.Count.ShouldBe(1);
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await Should.ThrowAsync<DatabaseException>(() =>
            ExecuteAsync(writer, "UPDATE t SET g='POINT(8 9)' RETURNING 1/(id-1)"));
        (await KeysAsync(db, writer)).ShouldBe(original);
        await ExecuteAsync(writer, "UPDATE t SET g='POINT(1 2)'");
        var moved = await KeysAsync(db, writer);
        moved.Count.ShouldBe(1);
        moved[0].ShouldNotBe(original[0]);
        (await RowsAsync(reader, search)).ShouldBe([[1]]);
        reader.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
        (await RowsAsync(writer, search)).ShouldBeEmpty();
        await ExecuteAsync(writer, "DELETE FROM t");
        (await KeysAsync(db, writer)).ShouldBeEmpty();
        (await RowsAsync(reader, search)).ShouldBe([[1]]);
        await pin.CommitAsync(CancellationToken.None);
        (await RowsAsync(reader, search)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Spatial rename, type rewrite, drop dependency and truncate preserve a usable index")]
    public async Task AlterTable_SpatialKey_ShouldKeepExtentAndRequireSrid()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-alter", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "INSERT INTO t VALUES (1,'POINT(0 0)')");
        await ExecuteAsync(session, ddl);
        await ExecuteAsync(session, "ALTER TABLE t RENAME COLUMN g TO position");
        string query = search.Replace("(g,", "(position,");
        (await RowsAsync(session, query)).ShouldBe([[1]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
        await RefuseAsync(session, "ALTER TABLE t DROP COLUMN position", "CS03056");
        await RefuseAsync(session, "ALTER TABLE t ALTER COLUMN position TYPE geometry", "CS05112");
        await ExecuteAsync(session, "ALTER TABLE t ALTER COLUMN position TYPE geometry(point,0)");
        (await RowsAsync(session, query)).ShouldBe([[1]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
        await ExecuteAsync(session, "TRUNCATE TABLE t");
        (await KeysAsync(db, session)).ShouldBeEmpty();
        await ExecuteAsync(session, "INSERT INTO t VALUES(2,'POINT(0 0)')");
        (await RowsAsync(session, query)).ShouldBe([[2]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DROP retires every spatial posting page")]
    [InlineData("DROP INDEX ix ON t")]
    [InlineData("DROP TABLE t")]
    public async Task ExecuteAsync_DropSpatialOwner_ShouldReleasePages(string drop)
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-drop", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, ddl);
        await ExecuteAsync(session, "INSERT INTO t VALUES (1,'LINESTRING(0 0,11 11)')");
        var registration = db.Catalog.GetIndexRegistrations().Single();
        registration.Definition.Kind.ShouldBe(IndexKind.Posting);
        ulong owner = db.IndexManager.PageOwner(registration);
        db.DataStorage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(0);
        await ExecuteAsync(session, drop);
        await DrainAsync(db);
        db.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        db.Catalog.GetIndexRegistrations().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A spatial script owns its index and the catalog keeps both methods on reopen")]
    public async Task OpenDatabaseAsync_ScriptIndex_ShouldKeepOwnershipAndExtent()
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        var builder = SqlDatabaseEngine.CreateBuilder("script");
        builder.Options.StorageStrategy = storage;
        builder.AddDatabase("db", database => database.Script("places",
            "CREATE TABLE t(id int,g geometry(geometry,0),e geography);" +
            "INSERT INTO t VALUES(1,'POINT(0 0)','POINT(180 0)');" + ddl + ";CREATE INDEX globe ON t USING SPATIAL(e)"));
        await using (var first = await builder.BuildAsync(CancellationToken.None)) { }
        await using var engine = SqlDatabaseEngine.Create("stored", new() { StorageStrategy = storage.CaptureDurableImages() });
        var db = await engine.OpenDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await RefuseAsync(session, "DROP INDEX ix ON t", "CS03066");
        (await RowsAsync(session, search)).ShouldBe([[1]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:ix");
        (await RowsAsync(session, "SELECT id FROM t WHERE ST_Intersects(e,geography 'POINT(-180 0)')")).ShouldBe([[1]]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("spatial:globe");
        (await RowsAsync(session, "SELECT direction FROM cohesion_schema.indexes WHERE index_name='ix'"))
            .ShouldBe([["SPATIAL (-10 -10, 10 10)"]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A failed spatial build releases its owner before a retry")]
    public async Task CreateIndex_FromRowsOverBudget_ShouldReclaimUnpublishedOwner()
    {
        await using var engine = SqlDatabaseEngine.Create("spatial-budget", new() { StatementMemoryBudget = 66000 });
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await ExecuteAsync(session, create);
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,'LINESTRING(-9 -9,9 9)')");
        ulong owner = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "owner-reserved") { owner = db.Catalog.CaptureTableReclamations().Single().ObjectId; }
        };
        try { await RefuseAsync(session, ddl, "CS05067"); }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }
        await DrainAsync(db);
        owner.ShouldBeGreaterThan(0UL);
        db.Catalog.GetIndexRegistrations().ShouldBeEmpty();
        db.Catalog.GetIndexes(db.Catalog.Tables.Single().ObjectId).ShouldBeEmpty();
        db.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        (await RowsAsync(session, search)).ShouldBe([[1]]);
        await ExecuteAsync(session, "DELETE FROM t");
        await ExecuteAsync(session, ddl);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Spatial builds reclaim a cancelled or interrupted owner and reopen a published tree")]
    [InlineData("chunk-committed", true)]
    [InlineData("posting-installed", false)]
    [InlineData("publication-after", false)]
    public async Task OpenDatabaseAsync_BuildBoundary_ShouldReclaimOnlyAbandonedPages(string stage, bool cancel)
    {
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("spatial-build", new() { StorageStrategy = storage });
        var db = await engine.CreateDatabaseAsync("db");
        await using var writer = await db.CreateSessionAsync();
        await ExecuteAsync(writer, create);
        await ExecuteAsync(writer, "INSERT INTO t VALUES " +
            string.Join(',', Enumerable.Range(1, 140).Select(i => $"({i},'LINESTRING(-11 0,11 0)')")));
        CrashCaptureSqlStorageStrategy? image = null;
        ulong owner = 0;
        using var stop = new CancellationTokenSource();
        SqlPlanExecutor.IndexBuildBoundary = (boundary, _, _) =>
        {
            if (stage != boundary || image is not null) { return; }
            owner = db.IndexManager.PageOwner(db.IndexManager.ExportRegistrations().Single());
            db.DataStorage.WriteBackDirtyPages(int.MaxValue);
            db.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            image = storage.CaptureDurableImages();
            if (cancel) { stop.Cancel(); }
        };
        try
        {
            if (cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(async () => await writer.ExecuteAsync(ddl, cancellationToken: stop.Token));
                await DrainAsync(db);
                db.Catalog.GetIndexRegistrations().ShouldBeEmpty();
                db.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
            }
            else { await ExecuteAsync(writer, ddl); }
        }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }

        await using var reopened = SqlDatabaseEngine.Create("spatial-build", new() { StorageStrategy = image.ShouldNotBeNull() });
        var recovered = await reopened.OpenDatabaseAsync("db");
        await DrainAsync(recovered);
        bool published = stage == "publication-after";
        (recovered.DataStorage.GetOwnerIndexPageCount(owner) > 0).ShouldBe(published);
        recovered.Catalog.GetIndexRegistrations().Count.ShouldBe(published ? 1 : 0);
        await using var reader = await recovered.CreateSessionAsync();
        (await RowsAsync(reader, search)).Count.ShouldBe(140);
        reader.LastStatementMetrics!.AccessPath.ShouldBe(published ? "spatial:ix" : "scan");
    }

    private static async Task DrainAsync(SqlDatabase db)
    {
        while (db.TableReclamation.HasWork)
        {
            db.TableReclamation.RunBatch(CancellationToken.None);
            await Task.Yield();
        }
    }

    private static async Task RefuseAsync(SqlDatabaseSession session, string sql, string code)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(() => ExecuteAsync(session, sql));
        failure.Diagnostics.ShouldContain(d => d.Code == code, sql + " " + failure.Message);
    }
}
