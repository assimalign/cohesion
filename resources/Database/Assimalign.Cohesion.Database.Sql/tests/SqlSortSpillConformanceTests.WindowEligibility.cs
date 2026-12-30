using System.IO;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    private const string windowQuery = "SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY id) FROM t";

    [Theory(DisplayName = "Cohesion Test [Sql] - Unused registrations leave window spill and rows unchanged (#1871)")]
    [InlineData("function")]
    [InlineData("sql-function")]
    [InlineData("cast")]
    [InlineData("domain")]
    [InlineData("sql-domain")]
    public async Task ExecuteAsync_UnusedWindowRegistration_ShouldSpill(string registration)
    {
        // Arrange
        var empty = await ReadAsync("empty", 262144);
        var fitting = await ReadAsync(registration, 8388608);

        // Act
        var spilled = await ReadAsync(registration, 262144);

        // Assert
        spilled.ShouldBe(empty);
        spilled.ShouldBe(fitting);

        async Task<RowValues[]> ReadAsync(string kind, long grant)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("unused-window");
            builder.Options.TempDirectory = Path.Combine(_root, kind + grant);
            builder.Options.StatementMemoryBudget = grant;
            switch (kind)
            {
                case "function":
                    builder.Functions.Add(SqlScalarFunction.Create("norm", static (string value) => value));
                    break;
                case "cast":
                    builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
                        static value => value ? 1 : 0, SqlCastContext.Explicit));
                    break;
                case "domain":
                    builder.Types.Add(SqlType.CreateDomain("positive", SqlType.Integer,
                        SqlScalarFunction.Create("positive_check", static (int value) => value > 0, SqlFunctionVolatility.Immutable)));
                    break;
            }
            await using var engine = await builder.BuildAsync();
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            session.Database.Catalog.ForceRowWindowsForTest = true;
            await Seed(session);
            if (kind == "sql-function") { await session.ExecuteAsync("CREATE FUNCTION norm(s TEXT) RETURNS TEXT IMMUTABLE RETURN s"); }
            if (kind == "sql-domain") { await session.ExecuteAsync("CREATE DOMAIN positive AS INT CHECK(VALUE>0)"); }
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(windowQuery);
            var rows = await Rows(result);
            long runs = SqlHashSpillMetrics.For(session.LastStatementMetrics!)?.Runs ?? 0;
            rows.Length.ShouldBe(4000);
            (runs > 0).ShouldBe(grant == 262144);
            return rows;
        }
    }

    private const string rank = "ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY id)";

    [Theory(DisplayName = "Cohesion Test [Sql] - A reached callback keeps the entire window statement on its base owner (#1871)")]
    [InlineData("SELECT observe_text(note)," + rank + " FROM t")]
    [InlineData(windowQuery + " WHERE observe_text(note)>=0")]
    [InlineData("SELECT id,ROW_NUMBER() OVER w FROM t WINDOW w AS(PARTITION BY observe_text(note) ORDER BY id)")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY observe_text(note)) FROM t")]
    [InlineData("SELECT LAG(observe_text(note)) OVER(PARTITION BY id%100 ORDER BY id) FROM t")]
    [InlineData("SELECT SUM(id) FILTER(WHERE observe_text(note)>0) OVER(PARTITION BY id%100 ORDER BY id) FROM t")]
    [InlineData("SELECT text_count(note) OVER(PARTITION BY id%100 ORDER BY id) FROM t")]
    [InlineData("SELECT text_count(note)," + rank + " FROM t GROUP BY id")]
    [InlineData("SELECT id," + rank + " FROM t GROUP BY id HAVING text_count(note)>0")]
    [InlineData(windowQuery + " ORDER BY observe_text(note)")]
    [InlineData("SELECT (SELECT observe_text('a'))," + rank + " FROM t")]
    [InlineData("SELECT id," + rank + " FROM (SELECT id,observe_text(note) AS n FROM t) d")]
    [InlineData("WITH w AS (SELECT note," + rank + " AS n FROM t) SELECT observe_text(note),n FROM w")]
    [InlineData("WITH w AS (SELECT id,observe_text(note) AS n FROM t) SELECT n," + rank + " FROM w")]
    [InlineData("WITH a AS (SELECT id,observe_text(note) AS n FROM t),b AS (SELECT * FROM a) SELECT n," + rank + " FROM b")]
    [InlineData(windowQuery + " UNION ALL SELECT observe_text('x'),1")]
    [InlineData("SELECT x.n," + rank + " FROM t CROSS JOIN LATERAL (SELECT observe_text(t.note) AS n) x")]
    [InlineData("SELECT t.id,ROW_NUMBER() OVER(PARTITION BY t.id%100 ORDER BY t.id) FROM t JOIN u ON observe_text(t.note)=u.id")]
    [InlineData("SELECT id," + rank + " FROM watched", "CREATE VIEW watched AS SELECT id,observe_text(note) AS n FROM t")]
    [InlineData("SELECT CASE WHEN FALSE THEN observe_text(note) ELSE id END," + rank + " FROM t")]
    [InlineData("SELECT observe_text('constant')," + rank + " FROM t")]
    [InlineData("SELECT observe_text(note || 'x')+id," + rank + " FROM t")]
    [InlineData("SELECT CAST(id>0 AS INT)," + rank + " FROM t")]
    [InlineData("SELECT CAST(id AS checked_int)," + rank + " FROM t")]
    [InlineData("SELECT CAST(id AS json_checked)," + rank + " FROM t",
        "CREATE DOMAIN json_checked AS INT CHECK(JSON_VALUE('[1]', '$[0]' RETURNING BIGINT)=1)")]
    [InlineData("SELECT upper_num(id)," + rank + " FROM t",
        "CREATE FUNCTION lower_num(x INT) RETURNS INT IMMUTABLE RETURN observe_text(CAST(x AS TEXT))",
        "CREATE FUNCTION upper_num(x INT) RETURNS INT IMMUTABLE RETURN lower_num(x)")]
    [InlineData("SELECT wrapped(id)," + rank + " FROM t",
        "CREATE FUNCTION wrapped(x INT) RETURNS INT IMMUTABLE RETURN CAST(x>0 AS INT)")]
    [InlineData("SELECT wrapped(id)," + rank + " FROM t",
        "CREATE FUNCTION wrapped(x INT) RETURNS INT STABLE RETURN (SELECT observe_text(CAST(x AS TEXT)))")]
    [InlineData("SELECT d.v," + rank + " FROM t CROSS JOIN readings() d",
        "CREATE FUNCTION readings() RETURNS TABLE(v INT) LANGUAGE SQL IMMUTABLE BEGIN ATOMIC SELECT observe_text('a'); END")]
    [InlineData("INSERT INTO target(n) SELECT " + rank + " FROM t", "CREATE TABLE target(n BIGINT,v INT DEFAULT current_length('x'))")]
    [InlineData("INSERT INTO target(n) SELECT " + rank + " FROM t", "CREATE TABLE target(n BIGINT,v INT DEFAULT observe_text('x'))")]
    [InlineData("INSERT INTO target(n) SELECT " + rank + " FROM t",
        "CREATE TABLE target(n BIGINT,v INT GENERATED ALWAYS AS (observe_text(CAST(n AS TEXT))) STORED)")]
    [InlineData("INSERT INTO target SELECT id>0," + rank + " FROM t", "CREATE TABLE target(v INT,n BIGINT)")]
    [InlineData("INSERT INTO target " + windowQuery, "CREATE TABLE target(v checked_int,n BIGINT)")]
    [InlineData("INSERT INTO target " + windowQuery, "CREATE DOMAIN sql_guard AS INT CHECK(VALUE>=0)",
        "CREATE TABLE target(v sql_guard,n BIGINT)")]
    [InlineData("INSERT INTO target SELECT note," + rank + " FROM t", "CREATE TABLE target(v TEXT,n BIGINT,CHECK(observe_text(v)>0))")]
    [InlineData("INSERT INTO target " + windowQuery + " RETURNING observe_text(CAST(v AS TEXT))", "CREATE TABLE target(v INT,n BIGINT)")]
    [InlineData("UPDATE u SET id=d.v FROM (SELECT id AS source_id,id>0 AS v," + rank + " AS n FROM t) d WHERE u.id=d.source_id")]
    [InlineData("CREATE TABLE copy_t AS SELECT c.v," + rank + " AS n FROM t CROSS JOIN c",
        "CREATE TABLE c(v checked_int)", "INSERT INTO c VALUES(1)")]
    [InlineData("CREATE TABLE copy_t AS SELECT d.v," + rank + " AS n FROM t CROSS JOIN flags() d",
        "CREATE FUNCTION flags() RETURNS TABLE(v INT) LANGUAGE SQL IMMUTABLE BEGIN ATOMIC SELECT TRUE; END")]
    public async Task ExecuteAsync_ReachedWindowCallback_ShouldKeepBase(string sql, string? setup = null, string? extra = null)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("reached-window");
        builder.Options.TempDirectory = Path.Combine(_root, "spill");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Functions.Add(SqlScalarFunction.Create("observe_text", static (string value) => value.Length, SqlFunctionVolatility.Immutable));
        builder.Functions.Add(SqlScalarFunction.Create("current_length", static (string value) => value.Length));
        builder.Functions.Add(SqlAggregateFunction.Create<long, string, long>("text_count", static () => 0,
            static (count, _) => count + 1, static count => count));
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            static value => value ? 1 : 0, SqlCastContext.Assignment));
        builder.Types.Add(SqlType.CreateDomain("checked_int", SqlType.Integer,
            SqlScalarFunction.Create("check_int", static (int value) => value >= 0, SqlFunctionVolatility.Immutable)));
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session);
        if (setup is not null) { await session.ExecuteAsync(setup); }
        if (extra is not null) { await session.ExecuteAsync(extra); }

        // Act
        database.Definitions.ForceSelectRetentionBasePath = true;
        var original = await RefusalAsync(session, sql);
        long baseRuns = SqlHashSpillMetrics.For(session.LastStatementMetrics!)?.Runs ?? 0;
        database.Definitions.ForceSelectRetentionBasePath = false;
        SqlPlan? bound = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => bound = plan;
        try
        {
            var actual = await RefusalAsync(session, sql);

            // Assert the binding separately. Some DML sources already use only the base path.
            (bound.ShouldNotBeNull().StatementUsage & SqlStatementUsage.Window).ShouldBe(SqlStatementUsage.Window, sql);
            bound.ValueSpillMode.ShouldBe(SqlValueSpillMode.None, sql);
            actual.ShouldBe(original);
            actual.ShouldBeOneOf("CS05079", "CS05067");
            (SqlHashSpillMetrics.For(session.LastStatementMetrics!)?.Runs ?? 0).ShouldBe(baseRuns);
            TempBytes(engine.TempSpace!).ShouldBe(0);
        }
        finally { SqlQueryExecutor.AfterPlan = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Binding excludes unselected overloads, cast slots and unused CTEs (#1871)")]
    [InlineData("SELECT matched(id)," + rank + " FROM t")]
    [InlineData("SELECT CAST(id AS INT)," + rank + " FROM t")]
    [InlineData("WITH unused AS (SELECT matched(note) FROM t) " + windowQuery)]
    [InlineData("SELECT json_num(id)," + rank + " FROM t",
        "CREATE FUNCTION json_num(x INT) RETURNS INT IMMUTABLE RETURN x*JSON_VALUE('[1]', '$[0]' RETURNING INT)")]
    public async Task ExecuteAsync_UnreachedWindowCallback_ShouldKeepSpill(string sql, string? setup = null)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("window-overloads");
        builder.Options.TempDirectory = Path.Combine(_root, "overloads");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Functions.Add(SqlScalarFunction.Create("matched", static (string value) => value.Length));
        builder.Functions.Add(SqlScalarFunction.Create("matched", static (int value) => value));
        builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
            static value => value ? 1 : 0, SqlCastContext.Assignment));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session);
        if (setup is not null) { await session.ExecuteAsync(setup); }
        await using var reference = (DatabaseResultSet)await session.ExecuteAsync(windowQuery);
        var expected = await Rows(reference);

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var actual = await Rows(result);

        // Assert
        actual.ShouldBe(expected);
        SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An expanded view remains spillable after an unrelated registration (#1871)")]
    [InlineData(417792)]
    [InlineData(131072)]
    public async Task ExecuteAsync_UnreachedWindowCallback_ShouldKeepViewSpill(long grant)
    {
        // Arrange
        await using var engine = await CreateWindowAsync("safe-view", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session, 1600);
        await SeedWindowReviewAsync(session);
        await session.ExecuteAsync("CREATE FUNCTION unused(s TEXT) RETURNS TEXT IMMUTABLE RETURN s");

        // Act
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync(WindowSweepSql(17));

        // Assert
        (await Rows(rows)).Length.ShouldBe(400);
        // At the larger grant the view's result alone needs a run.
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        if (grant == 417792) { SqlSortSpillMetrics.For(metrics).ShouldNotBeNull().PhysicalBytes.ShouldBeGreaterThan(0); }
        else { SqlHashSpillMetrics.For(metrics).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0); }
    }

    private static async Task<string> RefusalAsync(SqlDatabaseSession session, string sql)
    {
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (await session.ExecuteAsync(sql) is DatabaseResultSet rows) { await rows.DisposeAsync(); }
        });
        return failure.Diagnostics[0].Code!;
    }
}
