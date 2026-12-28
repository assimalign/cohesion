using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - An INSERT over a large membership uses files with a conflict clause and a partial index")]
    [InlineData("ON CONFLICT DO NOTHING")]
    [InlineData("ON CONFLICT(id) DO NOTHING")]
    [InlineData("ON CONFLICT(id) DO UPDATE SET k=0")]
    [InlineData("ON CONFLICT(id) DO UPDATE SET k=sink.k+1 WHERE sink.k<9 RETURNING k")]
    [InlineData("", true)]
    public async Task ExecuteAsync_InsertOverLargeMembership_ShouldSpill(string conflict, bool partialIndex = false)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("files",
            new() { TempDirectory = Path.Combine(_root, "files"), StatementMemoryBudget = 262144 });
        await using var memory = SqlDatabaseEngine.Create("memory", new() { StatementMemoryBudget = 262144 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var limited = await (await memory.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var target in new[] { session, limited })
        {
            await Seed(target);
            await target.ExecuteAsync("CREATE TABLE sink(id INT PRIMARY KEY,k INT)");
            if (partialIndex) { await target.ExecuteAsync("CREATE INDEX sink_k ON sink(k) WHERE k>5"); }
        }
        string sql = "INSERT INTO sink SELECT id,7 FROM u WHERE id IN (SELECT id FROM t) " + conflict;

        // Act
        await using (var result = await session.ExecuteAsync(sql) as DatabaseResultSet) { }
        var refusal = await RefusalAsync(limited, sql);

        // Assert
        refusal.ShouldBe("CS05067");
        await using var written = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,k FROM sink");
        (await Rows(written)).ShouldBe([new RowValues([1, 7])]);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An INSERT with a conflict clause counts the expressions that it can run")]
    [InlineData("INSERT INTO plain SELECT id,id FROM t ON CONFLICT DO NOTHING", true)]
    [InlineData("INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=1", true)]
    [InlineData("INSERT INTO plain(id) SELECT id FROM t ON CONFLICT(id) DO UPDATE SET n=plain.n+1 WHERE plain.n<5 RETURNING n", true)]
    [InlineData("INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=LENGTH(watched('x'))", false)]
    [InlineData("INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=1 WHERE watched('x')='x'", false)]
    [InlineData("INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=1 RETURNING watched('x')", false)]
    [InlineData("INSERT INTO worded SELECT id,note FROM t ON CONFLICT(id) DO UPDATE SET s='x'", true)]
    [InlineData("INSERT INTO worded SELECT id,note FROM t ON CONFLICT(id) DO UPDATE SET s=DEFAULT", false)]
    [InlineData("INSERT INTO worded(id) SELECT id FROM t ON CONFLICT DO NOTHING", false)]
    [InlineData("INSERT INTO ranged SELECT id,id FROM t ON CONFLICT DO NOTHING", false)]
    [InlineData("INSERT INTO ranged(id) SELECT id FROM t ON CONFLICT DO NOTHING", false)]
    [InlineData("INSERT INTO guarded SELECT id,id FROM t ON CONFLICT DO NOTHING", false)]
    [InlineData("INSERT INTO parent SELECT id FROM t ON CONFLICT DO NOTHING", true)]
    [InlineData("INSERT INTO parent SELECT id FROM t ON CONFLICT(id) DO UPDATE SET id=EXCLUDED.id", false)]
    [InlineData("INSERT INTO filtered SELECT id,id FROM t", false)]
    public async Task ExecuteAsync_InsertWithConflictClause_ShouldCountReachedDefinitions(string sql, bool spills)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("reached", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8);
        await SeedTargetsAsync(session);
        await session.ExecuteAsync("CREATE FUNCTION watched(p TEXT) RETURNS TEXT IMMUTABLE RETURN p");
        await session.ExecuteAsync("CREATE TABLE worded(id INT PRIMARY KEY,s TEXT DEFAULT watched('x'))");
        await session.ExecuteAsync("CREATE DOMAIN positive AS INT CHECK(VALUE>=0)");
        await session.ExecuteAsync("CREATE TABLE ranged(id INT PRIMARY KEY,n positive)");
        await session.ExecuteAsync("CREATE TABLE guarded(id INT PRIMARY KEY,n INT CHECK(LENGTH(watched('x'))=1))");
        // A new domain leaves the stored expressions of every table unbound. The first run binds them.
        await session.ExecuteAsync("CREATE DOMAIN small AS INT CHECK(VALUE<9)");

        // Act
        var first = await ModeAsync(session, sql);
        var second = await ModeAsync(session, sql);

        // Assert
        first.ShouldBe(spills ? SqlValueSpillMode.ValueRunsAndIndexedPartitions : SqlValueSpillMode.None);
        second.ShouldBe(first);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A write whose parts binding cannot tell counts the whole catalog")]
    [InlineData("INSERT INTO filtered SELECT id,id FROM t")]
    [InlineData("INSERT INTO parent SELECT id FROM t ON CONFLICT(id) DO UPDATE SET id=EXCLUDED.id")]
    [InlineData("INSERT INTO filtered VALUES(1,1)")]
    [InlineData("UPDATE parent SET id=id")]
    [InlineData("UPDATE filtered SET n=n")]
    [InlineData("DELETE FROM parent WHERE id IN (SELECT id FROM t)")]
    [InlineData("MERGE INTO parent USING t ON parent.id=t.id WHEN MATCHED THEN DELETE")]
    public async Task ExecuteAsync_WriteWithUnknownParts_ShouldCountWholeCatalog(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("unknown", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8);
        await SeedTargetsAsync(session);

        // Act
        var empty = await RunAsync();
        await session.ExecuteAsync("CREATE FUNCTION counted(p INT) RETURNS INT IMMUTABLE RETURN p");
        var numeric = await RunAsync();
        await session.ExecuteAsync("CREATE FUNCTION watched(p TEXT) RETURNS TEXT IMMUTABLE RETURN p");
        var text = await RunAsync();
        await session.ExecuteAsync("DROP FUNCTION watched(TEXT)");
        await session.ExecuteAsync("CREATE DOMAIN positive AS INT CHECK(VALUE>=0)");
        var domain = await RunAsync();

        // Assert
        empty.ShouldBe(SqlValueSpillMode.ValueRunsAndIndexedPartitions);
        numeric.ShouldBe(SqlValueSpillMode.ValueRuns);
        text.ShouldBe(SqlValueSpillMode.None);
        domain.ShouldBe(SqlValueSpillMode.None);

        // A catalog change leaves the table's stored expressions unbound. The first run binds them.
        async Task<SqlValueSpillMode> RunAsync()
        {
            var first = await ModeAsync(session, sql);
            (await ModeAsync(session, sql)).ShouldBe(first);
            return first;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A conflict update counts an application's assignment cast")]
    [InlineData(SqlCastContext.Assignment, false)]
    [InlineData(SqlCastContext.Explicit, true)]
    public async Task ExecuteAsync_ConflictUpdateWithCast_ShouldCountAssignment(SqlCastContext context, bool spills)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("assigned");
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            static value => value ? 1 : 0, context));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8);
        await SeedTargetsAsync(session);

        // Act
        var plain = await ModeAsync(session, "INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=EXCLUDED.n");
        var converted = await ModeAsync(session, "INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=EXCLUDED.n>3");
        var untyped = await ModeAsync(session, "INSERT INTO plain SELECT id,id FROM t ON CONFLICT(id) DO UPDATE SET n=NULL");

        // Assert
        plain.ShouldBe(SqlValueSpillMode.ValueRunsAndIndexedPartitions);
        converted.ShouldBe(spills ? SqlValueSpillMode.ValueRunsAndIndexedPartitions : SqlValueSpillMode.None);
        untyped.ShouldBe(converted);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The first INSERT into a stored table with a check and a default uses files")]
    public async Task ExecuteAsync_FirstInsertAfterOpening_ShouldSpill()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var created = SqlDatabaseEngine.Create("stored", new() { StorageStrategy = storage }))
        {
            await using var session = await (await created.CreateDatabaseAsync("db")).CreateSessionAsync();
            await Seed(session);
            await session.ExecuteAsync("CREATE TABLE sink(id INT CHECK(id>=0),n INT DEFAULT 5+2)");
        }
        await using var engine = SqlDatabaseEngine.Create("stored", new()
        {
            StorageStrategy = storage.CaptureDurableImages(),
            TempDirectory = Path.Combine(_root, "stored"),
            StatementMemoryBudget = 262144,
        });
        await using var opened = await (await engine.OpenDatabaseAsync("db")).CreateSessionAsync();

        // Act
        var mode = await ModeAsync(opened, "INSERT INTO sink(id) SELECT id FROM u WHERE id IN (SELECT id FROM t)");

        // Assert
        mode.ShouldBe(SqlValueSpillMode.ValueRunsAndIndexedPartitions);
        await using var written = (DatabaseResultSet)await opened.ExecuteAsync("SELECT id,n FROM sink");
        (await Rows(written)).ShouldBe([new RowValues([1, 7])]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cached window over a function that reads a view follows the catalog")]
    public async Task ExecuteAsync_WindowOverFunctionThatReadsView_ShouldFollowCatalog()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("viewed", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8);
        await session.ExecuteAsync("CREATE VIEW seen AS SELECT id FROM u");
        await session.ExecuteAsync("CREATE FUNCTION beside(p INT) RETURNS INT STABLE RETURN (SELECT p+MAX(id) FROM seen)");
        (bool Hit, SqlValueSpillMode Mode) last = default;
        session.Database.PlanCache.Planned = (plan, hit) => last = (hit, plan.ValueSpillMode);
        try
        {
            // Act
            var first = await ExecuteAsync();
            var second = await ExecuteAsync();
            await session.ExecuteAsync("CREATE FUNCTION watched(p TEXT) RETURNS TEXT IMMUTABLE RETURN p");
            var third = await ExecuteAsync();
            await session.ExecuteAsync("DROP FUNCTION watched(TEXT)");
            var fourth = await ExecuteAsync();

            // Assert
            first.ShouldBe((false, SqlValueSpillMode.ValueRuns));
            second.ShouldBe((true, SqlValueSpillMode.ValueRuns));
            third.ShouldBe((false, SqlValueSpillMode.None));
            fourth.ShouldBe((false, SqlValueSpillMode.ValueRuns));
        }
        finally { session.Database.PlanCache.Planned = null; }

        async Task<(bool Hit, SqlValueSpillMode Mode)> ExecuteAsync()
        {
            last = default;
            await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT beside(id)," + rank + " FROM t");
            (await Rows(result)).Length.ShouldBe(8);
            return last;
        }
    }

    // plain has no stored expressions. An update of parent cascades, and filtered has a partial index.
    private static async Task SeedTargetsAsync(SqlDatabaseSession session)
    {
        await session.ExecuteAsync("CREATE TABLE plain(id INT PRIMARY KEY,n INT)");
        await session.ExecuteAsync("CREATE TABLE parent(id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE child(id INT REFERENCES parent(id) ON UPDATE CASCADE)");
        await session.ExecuteAsync("CREATE TABLE filtered(id INT,n INT)");
        await session.ExecuteAsync("CREATE INDEX filtered_n ON filtered(n) WHERE n>5");
    }

    private static async Task<SqlValueSpillMode> ModeAsync(SqlDatabaseSession session, string sql)
    {
        SqlPlan? bound = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => bound ??= plan;
        try
        {
            await using (var result = await session.ExecuteAsync(sql) as DatabaseResultSet) { }
            return bound.ShouldNotBeNull(sql).ValueSpillMode;
        }
        finally { SqlQueryExecutor.AfterPlan = null; }
    }
}
