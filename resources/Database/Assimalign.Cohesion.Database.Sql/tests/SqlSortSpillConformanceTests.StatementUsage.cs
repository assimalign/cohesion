using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Joins and groups can spill below a fitting window")]
    [InlineData("FULL")]
    [InlineData("LEFT")]
    [InlineData("RIGHT")]
    [InlineData("FULL", true)]
    [InlineData("GROUP", true)]
    public async Task ExecuteAsync_WindowOverOuterJoinOrGroup_ShouldSpillBuild(string kind, bool numeric = false)
    {
        // Arrange
        await using var reference = SqlDatabaseEngine.Create("large", new());
        await using var limited = await Create("small", 262144);
        await using var a = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedHashJoin(a);
        await SeedHashJoin(b);
        if (numeric)
        {
            const string function = "CREATE FUNCTION key_of(p INT) RETURNS INT IMMUTABLE RETURN p";
            await a.ExecuteAsync(function);
            await b.ExecuteAsync(function);
        }
        string key = numeric ? "key_of(r.id)" : "r.id";
        string sql = kind == "GROUP"
            ? "SELECT id,RANK() OVER(ORDER BY key_of(id)) FROM jl GROUP BY id HAVING id<5"
            : $"SELECT l.id,RANK() OVER(ORDER BY {key}) FROM jl l {kind} JOIN jr r " +
              "ON l.id=r.id WHERE l.id+r.id<2010";

        // Act
        await using var expected = (DatabaseResultSet)await a.ExecuteAsync(sql);
        await using var actual = (DatabaseResultSet)await b.ExecuteAsync(sql);

        // Assert
        var rows = await Rows(actual);
        rows.Length.ShouldBe(kind == "GROUP" ? 4 : 5);
        rows.ShouldBe(await Rows(expected));
        var metrics = b.LastStatementMetrics.ShouldNotBeNull();
        SqlHashSpillMetrics.For(metrics).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(limited.TempSpace!).ShouldBe(0);
        Files(limited).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Unused functions, domains and casts leave plain statements eligible for files")]
    [InlineData("SELECT id FROM u WHERE id IN (SELECT id FROM t)")]
    [InlineData("SELECT id FROM t UNION SELECT id FROM u")]
    [InlineData("SELECT CAST(id AS TEXT) FROM t UNION SELECT CAST(id AS TEXT) FROM u")]
    [InlineData("SELECT DISTINCT id FROM t")]
    [InlineData("SELECT id FROM t ORDER BY k")]
    [InlineData("SELECT id,COUNT(*) FROM t GROUP BY id")]
    [InlineData("SELECT b.id FROM t a FULL JOIN t b ON b.id=a.id WHERE a.id+b.id<10")]
    [InlineData("INSERT INTO u SELECT id FROM t UNION SELECT id FROM u")]
    [InlineData("CREATE TABLE copied AS SELECT id FROM t UNION SELECT id FROM u")]
    public async Task ExecuteAsync_UnusedDefinitions_ShouldKeepStatementSpill(string sql)
    {
        // Arrange
        await using var reference = SqlDatabaseEngine.Create("empty", new());
        await using var a = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        var builder = SqlDatabaseEngine.CreateBuilder("defined");
        builder.Options.TempDirectory = Path.Combine(_root, "defined");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            static value => value ? 1 : 0, SqlCastContext.Explicit));
        await using var limited = await builder.BuildAsync();
        await using var b = await (await limited.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(a);
        await Seed(b);
        await b.ExecuteAsync("CREATE FUNCTION f1(p INT) RETURNS INT IMMUTABLE RETURN p");
        await b.ExecuteAsync("CREATE FUNCTION f2(p TEXT) RETURNS TEXT IMMUTABLE RETURN p");
        await b.ExecuteAsync("CREATE DOMAIN d1 AS INT CHECK(VALUE>=0)");
        var expected = await ExecuteAsync(a);
        SqlPlan? bound = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => bound ??= plan;
        try
        {
            // Act
            var actual = await ExecuteAsync(b);

            // Assert
            bound.ShouldNotBeNull().ValueSpillMode.ShouldBe(SqlValueSpillMode.ValueRunsAndIndexedPartitions);
            actual.ShouldBe(expected, sql);
            TempBytes(limited.TempSpace!).ShouldBe(0);
            Files(limited).ShouldBe(0);
        }
        finally { SqlQueryExecutor.AfterPlan = null; }

        async Task<RowValues[]> ExecuteAsync(SqlDatabaseSession session)
        {
            var result = await session.ExecuteAsync(sql);
            var metrics = session.LastStatementMetrics!;
            metrics.HashMemoryBytes.ShouldBe(0);
            metrics.PlainSelectMemoryBytes.ShouldBe(0);
            if (result is not DatabaseResultSet)
            {
                string table = sql.StartsWith("INSERT", System.StringComparison.Ordinal) ? "u" : "copied";
                result = await session.ExecuteAsync("SELECT id FROM " + table);
            }
            await using var reader = (DatabaseResultSet)result;
            return await Rows(reader);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Plain plans include used callbacks through views, bodies and writes")]
    public async Task ExecuteAsync_StatementUsage_ShouldFollowReachedDefinitions()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("used");
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            static value => value ? 1 : 0, SqlCastContext.Explicit));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8);
        await session.ExecuteAsync("CREATE DOMAIN d1 AS INT CHECK(VALUE>=0)");
        await session.ExecuteAsync("CREATE FUNCTION f1(p INT) RETURNS INT IMMUTABLE RETURN p");
        await session.ExecuteAsync("CREATE FUNCTION f2(p TEXT) RETURNS TEXT IMMUTABLE RETURN p");
        await session.ExecuteAsync("CREATE VIEW v AS SELECT f2(note) AS s FROM t");
        await session.ExecuteAsync("CREATE VIEW nested AS SELECT * FROM v");
        await session.ExecuteAsync("CREATE FUNCTION body1(p INT) RETURNS INT STABLE " +
            "RETURN (SELECT CAST(f2(CAST(p AS TEXT)) AS INT))");
        await session.ExecuteAsync("CREATE TABLE checked_target(id d1)");
        await session.ExecuteAsync("CREATE TABLE defaults(id INT,s TEXT DEFAULT f2('x'))");
        string[] statements =
        [
            "SELECT * FROM v",
            "SELECT * FROM nested",
            "SELECT body1(id) FROM t",
            "SELECT CAST(id>0 AS INT) FROM t",
            "SELECT CAST(id AS d1) FROM t",
            "INSERT INTO checked_target SELECT id FROM t",
            "INSERT INTO defaults(id) SELECT id FROM t",
            "CREATE TABLE copy_v AS SELECT s FROM nested",
            "UPDATE u SET id=t.id FROM t WHERE u.id=t.id AND f2(t.note) IS NOT NULL",
            "DELETE FROM u USING t WHERE u.id=t.id AND f2(t.note) IS NOT NULL",
            "MERGE INTO u USING t ON u.id=t.id WHEN MATCHED THEN UPDATE SET id=body1(t.id)",
        ];
        SqlPlan? bound = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => bound ??= plan;
        try
        {
            // Act and assert
            foreach (var sql in statements)
            {
                bound = null;
                if (await session.ExecuteAsync(sql) is DatabaseResultSet result) { await result.DisposeAsync(); }
                bound.ShouldNotBeNull(sql).ValueSpillMode.ShouldBe(SqlValueSpillMode.None, sql);
            }
            bound = null;
            await using var numeric = (DatabaseResultSet)await session.ExecuteAsync("SELECT f1(id) FROM t");
            bound.ShouldNotBeNull().ValueSpillMode.ShouldBe(SqlValueSpillMode.ValueRuns);
        }
        finally { SqlQueryExecutor.AfterPlan = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Only a reached numeric SQL function disables indexed membership")]
    public async Task ExecuteAsync_Membership_ShouldUseOnlyReachedNumericFunctions()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("numeric");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Options.TempDirectory = Path.Combine(_root, "numeric");
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        const string query = "SELECT id FROM u WHERE id IN (SELECT id FROM t)";
        await using var original = (DatabaseResultSet)await session.ExecuteAsync(query);
        var expected = await Rows(original);
        await session.ExecuteAsync("CREATE FUNCTION f1(p INT) RETURNS INT IMMUTABLE RETURN p");

        // Act
        await using var unused = (DatabaseResultSet)await session.ExecuteAsync(query);
        var used = await Should.ThrowAsync<DatabaseException>(() =>
            session.ExecuteAsync("SELECT id FROM u WHERE f1(id) IN (SELECT id FROM t)").AsTask());

        // Assert
        expected.Length.ShouldBe(1);
        (await Rows(unused)).ShouldBe(expected);
        used.Diagnostics[0].Code.ShouldBe("CS05067");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Declared writes and specialized plan cache hits carry their own usage")]
    public async Task BuildAsync_ScriptAndCache_ShouldIncludeStoredExpressions()
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("script");
        builder.Functions.Add(SqlScalarFunction.Create("text_len", static (string value) => value.Length,
            SqlFunctionVolatility.Immutable));
        builder.AddDatabase("db", db => db.Script("objects",
            "CREATE TABLE t(v INT, n INT GENERATED ALWAYS AS (v+1) VIRTUAL);" +
            "CREATE TABLE sink(id INT, v INT DEFAULT text_len('xyz'));" +
            "INSERT INTO t(v) VALUES(2); INSERT INTO sink(id) SELECT n FROM t;"));
        SqlPlan? write = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => { if (plan is SqlInsertSelectPlan) { write = plan; } };
        try
        {
            // Act
            await using var engine = await builder.BuildAsync();
            engine.TryGetDatabase("db", out var database).ShouldBeTrue();
            await using var session = await database!.CreateSessionAsync();
            bool hit = false;
            SqlPlan? current = null;
            database.PlanCache.Planned = (plan, cached) => { current = plan; hit = cached; };
            try
            {
                const string sql = "SELECT n FROM t WHERE n>0";
                await using var first = (DatabaseResultSet)await session.ExecuteAsync(sql);
                var original = current.ShouldNotBeNull();
                hit.ShouldBeFalse();
                await using var second = (DatabaseResultSet)await session.ExecuteAsync(sql);

                // Assert
                write.ShouldNotBeNull().ValueSpillMode.ShouldBe(SqlValueSpillMode.None);
                hit.ShouldBeTrue();
                original.ValueSpillMode.ShouldBe(SqlValueSpillMode.ValueRunsAndIndexedPartitions);
                current.ShouldNotBeSameAs(original);
                current!.StatementUsage.ShouldBe(original.StatementUsage);
                current.ValueSpillMode.ShouldBe(original.ValueSpillMode);
                (await Rows(second)).ShouldBe(await Rows(first));
            }
            finally { database.PlanCache.Planned = null; }
        }
        finally { SqlQueryExecutor.AfterPlan = null; }
    }
}
