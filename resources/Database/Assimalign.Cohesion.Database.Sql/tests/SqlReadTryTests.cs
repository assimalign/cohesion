using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlReadTryTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "sql-read-try-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) { Directory.Delete(_folder, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The first row past the projected work limit abandons the read")]
    public void TryExceeded_ProjectedWork_ShouldCompareTheWholePage()
    {
        // OFFSET 3 and LIMIT 7 need ten qualifying rows. Exact equality keeps the read.
        foreach (var (found, last) in new[] { (0, 100), (1, 200), (9, 1000) })
        {
            SqlPlanExecutor.TryExceeded(1000, 10, found, last).ShouldBeFalse();
            SqlPlanExecutor.TryExceeded(1000, 10, found, last + 1).ShouldBeTrue();
        }
        SqlPlanExecutor.TryExceeded(1000, long.MaxValue, 0, 32).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Driver reads stay bounded for a selective residual, HAVING and a losing join")]
    public async Task ExecuteAsync_UncountedPredicates_ShouldBoundTheExtraVisits()
    {
        // Arrange. Ten records per k, in a different order from the heap.
        await using var engine = SqlDatabaseEngine.Create("read-try", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE h(id BIGINT PRIMARY KEY,k INT NOT NULL,v INT NOT NULL," +
            "f INT NOT NULL,g INT NOT NULL,pad VARCHAR(80) NOT NULL)");
        await Execute(session, "INSERT INTO h SELECT n,MOD(n*7919,20000),MOD(n*31,1000)," +
            "MOD(CAST(n AS BIGINT)*104729,100003),MOD(n,7),'some text that makes the row a bit wider ' ||" +
            " CAST(n AS VARCHAR(12)) FROM GENERATE_SERIES(1,200000) s(n)");
        await Execute(session, "CREATE INDEX h_k ON h(k)");
        await Execute(session, "CREATE TABLE d(id INT PRIMARY KEY,name VARCHAR(40) NOT NULL,r INT NOT NULL)");
        await Execute(session, "INSERT INTO d SELECT n,'name ' || CAST(n AS VARCHAR(12)),MOD(n,50)" +
            " FROM GENERATE_SERIES(0,19999) s(n)");

        const string total = "SELECT k,SUM(v) FROM h";
        const string distinct = "SELECT DISTINCT k FROM h";
        const string where = " WHERE f=12345";
        const string group = " GROUP BY k";
        const string ordered = " ORDER BY k";
        const string limit = " LIMIT 10";
        const string having = " HAVING SUM(v)>1000000";
        const string pairs = "SELECT h.k,d.name,SUM(h.v) FROM h JOIN d ON d.id=h.k";
        const string byPair = " GROUP BY h.k,d.name ORDER BY h.k LIMIT 10";
        const string from = " FROM d JOIN h ON h.k=d.id";
        const string joined = "SELECT d.id,SUM(h.v)" + from;
        const string plain = "SELECT d.id,h.v" + from;
        const string byId = " ORDER BY d.id LIMIT 10";
        const string byGroup = " GROUP BY d.id" + byId;

        // Act / Assert. The first ten groups need one boundary row. A rejected
        // page must charge the discarded prefix as well as the successful scan.
        foreach (var (sql, count, least, most) in new (string, int, long, long)[]
        {
            (total + group + ordered + limit, 10, 101, 101),
            (total + where + group + ordered + limit, 2, 200001, 225000),
            (total + " WHERE f<10" + group + ordered + limit, 10, 80000, 225000),
            (total + where + group + limit, 2, 200000, 225000),
            (total + group + having + ordered + limit, 0, 200001, 225000),
            (total + group + having + limit, 0, 200000, 225000),
            (distinct + where + ordered + limit, 2, 200000, 225000),
            (distinct + where + limit, 2, 200000, 225000),
            ("SELECT k,v FROM h" + where + ordered + limit, 2, 200000, 225000),
            (total + group, 20000, 200000, 200000),
            (total + group + ordered, 20000, 200000, 200000),
            (distinct + ordered, 20000, 200000, 200000),
            (distinct, 20000, 200000, 200000),
            (pairs + where + byPair, 2, 200000, 280000),
            (pairs + byPair, 10, 100, 256),
            (joined + where + byGroup, 2, 200000, 280000),
            (plain + where + byId, 2, 200000, 280000),
            (plain + " WHERE d.r=60" + byId, 0, 20000, 280000),
            (joined + " WHERE d.r=60" + byGroup, 0, 20000, 280000),
            (joined + byGroup, 10, 100, 256),
        })
        {
            var result = await Rows(session, sql);
            result.Length.ShouldBe(count, sql);
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            metrics.RecordsExamined.ShouldBeInRange(least, most, sql);
            metrics.PlainSelectMemoryBytes.ShouldBe(0, sql);
            metrics.HashMemoryBytes.ShouldBe(0, sql);
            if (count == 2)
            {
                var keys = result.Select(row => row[0].ShouldBeOfType<int>());
                (sql.Contains("ORDER BY", StringComparison.Ordinal) ? keys : keys.Order()).ShouldBe([4829, 8586], sql);
            }
            if (count == 10 && most <= 256)
            { result.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe(Enumerable.Range(0, 10), sql); }
        }
        (await Plan(session, total + group + ordered + limit)).ShouldNotContain("try_rows=", Case.Sensitive);
        (await Plan(session, total + group + having + ordered + limit, true)).ShouldContain("reason=rows", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A late page passes from the winning read to its consumer exactly once")]
    public async Task ExecuteAsync_LatePage_ShouldDiscardTheFirstPrefix()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("late-try", new());
        await using var session = await SeedAsync(engine);
        const string select = "SELECT k,SUM(v) AS amount FROM t WHERE f>0 GROUP BY k ORDER BY k LIMIT 7 OFFSET 3";
        const string late = "SELECT k,SUM(v) FROM t WHERE f=2 GROUP BY k ORDER BY k LIMIT 10";
        const string nine = "SELECT k,SUM(v) FROM t WHERE v<10 OR f=2 GROUP BY k ORDER BY k LIMIT 10";
        const string success = "SELECT k,SUM(v) FROM t WHERE f>=0 GROUP BY k ORDER BY k LIMIT 10";

        // Act / Assert. The first read fills the page. For the others, count the
        // accepted groups before the long gap, including groups skipped by OFFSET.
        string completed = await Plan(session, success, true);
        completed.ShouldContain("try_abandoned=false", Case.Sensitive);
        completed.ShouldContain("try_read=11", Case.Sensitive);
        (await Plan(session, select)).ShouldContain("try_rows=", Case.Sensitive);
        long first = 0;
        foreach (var (sql, found, expected) in new (string, int, int[])[]
        {
            (late, 0, [8189, 8190, 8191, 8192]),
            (select, 1, [8191, 8192]),
            (nine, 9, [1, 2, 3, 4, 5, 6, 7, 8, 9, 8189]),
        })
        {
            var rows = await Rows(session, sql);
            rows.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe(expected);
            rows.Select(row => row[1].ShouldBeOfType<decimal>()).ShouldBe(expected.Select(k => (decimal)k));
            long tried = session.LastStatementMetrics!.RecordsExamined - 8192;
            if (found == 0) { tried.ShouldBeInRange(32L, 800L, sql); first = tried; }
            tried.ShouldBeInRange((first - 32) * (found + 1) + 1, first * (found + 1), sql);
            string plan = await Plan(session, sql, true);
            plan.ShouldContain("try_abandoned=true", Case.Sensitive);
            plan.ShouldContain("reason=rows", Case.Sensitive);
            plan.ShouldContain("try_read=" + tried, Case.Sensitive);
        }
        await Execute(session, "CREATE TABLE dst(k INT PRIMARY KEY,amount NUMERIC)");
        await Execute(session, "INSERT INTO dst " + select);
        (await Rows(session, "SELECT k FROM dst ORDER BY k")).Select(row => row[0].ShouldBeOfType<int>())
            .ShouldBe([8191, 8192]);
        var sum = await Rows(session, $"SELECT COUNT(*),SUM(amount) FROM ({select}) d");
        sum.Single()[0].ShouldBeOfType<long>().ShouldBe(2L);
        sum.Single()[1].ShouldBeOfType<decimal>().ShouldBe(16383m);

        // A failure in the ordered prefix is observable. The first row of the heap is another key.
        const string fails = "SELECT k,SUM(1/(k-1)) FROM t WHERE f>0 GROUP BY k ORDER BY k LIMIT 10";
        await Refuses(session, fails, "CS02001");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A repeated inner read abandons its page at most once per statement")]
    public async Task ExecuteAsync_CorrelatedPage_ShouldRememberAbandonment()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("repeated-try", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE probes(x INT)");
        await Execute(session, "INSERT INTO probes VALUES(3),(4),(5)");
        const string select = "SELECT x,(SELECT k FROM t WHERE f>=p.x GROUP BY k ORDER BY k LIMIT 1 OFFSET 9)" +
            " FROM probes p";

        // Act. The same inner read serves three different bindings. They all miss.
        (await Rows(session, select + " WHERE x=3")).Single()[1].ShouldBeNull();
        long one = session.LastStatementMetrics!.RecordsExamined;
        var rows = await Rows(session, select);

        // Assert
        rows.Length.ShouldBe(3);
        rows.ShouldAllBe(row => row[1] == null);
        one.ShouldBeGreaterThan(8192L + 3);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(one + 2 * 8192);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A refused hash fallback reopens the ordered read without a stop threshold")]
    public async Task ExecuteAsync_RefusedFallback_ShouldFinishInOrder()
    {
        // Arrange. Every group must be seen, but only four qualify. All groups together exceed the grant.
        await using var engine = Limited(131072, false);
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT k,SUM(v) FROM t GROUP BY k HAVING SUM(v)>8188 ORDER BY k LIMIT 10";
        session.Database.Catalog.DisableReadOrder = true;
        await Refuses(session, sql, "CS05067");
        session.Database.Catalog.DisableReadOrder = false;

        // Act
        var rows = await Rows(session, sql);

        // Assert
        rows.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe([8189, 8190, 8191, 8192]);
        session.LastStatementMetrics!.RecordsExamined.ShouldBeGreaterThan(8192L);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Row locks, sequences and volatile projections never see a repeated prefix")]
    public async Task ExecuteAsync_ObservableWork_ShouldRunOnce()
    {
        // Arrange
        var calls = new List<long>();
        var builder = SqlDatabaseEngine.CreateBuilder("observable-try");
        builder.Functions.Add(SqlScalarFunction.Create("mark_value", (long k) => { calls.Add(k); return k; }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE SEQUENCE s");
        const string page = " FROM t WHERE f>0 GROUP BY k ORDER BY k LIMIT 10";
        const string locked = "SELECT k FROM t WHERE f>0 ORDER BY k LIMIT 10 FOR UPDATE";

        // Act / Assert
        (await Plan(session, "SELECT k" + page)).ShouldContain("try_rows=", Case.Sensitive);
        foreach (string projection in new[] { "mark_value(k)", "nextval('s')" })
        {
            string sql = "SELECT k," + projection + page;
            (await Plan(session, sql)).ShouldNotContain("try_rows=", Case.Sensitive);
            (await Rows(session, sql)).Select(row => row[0].ShouldBeOfType<int>()).ShouldBe([1, 8189, 8190, 8191, 8192]);
        }
        calls.Order().ShouldBe([1L, 8189L, 8190L, 8191L, 8192L]);
        (await Rows(session, "SELECT nextval('s')")).Single()[0].ShouldBeOfType<long>().ShouldBe(6L);
        calls.Clear();
        const string many = "SELECT k,mark_value(k) FROM t WHERE f>=0 GROUP BY k ORDER BY k LIMIT 10";
        (await Rows(session, many)).Length.ShouldBe(10);
        calls.ShouldBe(Enumerable.Range(1, 10).Select(n => (long)n));
        calls.Clear();
        const string plain = "SELECT k,mark_value(k) FROM t WHERE f>=0 ORDER BY k LIMIT 10";
        (await Rows(session, plain)).Length.ShouldBe(10);
        calls.ShouldBe(Enumerable.Range(1, 10).Select(n => (long)n));
        calls.Clear();
        const string child = "SELECT k FROM t WHERE (SELECT mark_value(t.f))>0 ORDER BY k LIMIT 10";
        (await Plan(session, child)).ShouldNotContain("try_rows=", Case.Sensitive);
        (await Rows(session, child)).Length.ShouldBe(5);
        calls.Count.ShouldBe(8192);

        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        (await Plan(session, locked)).ShouldNotContain("try_rows=", Case.Sensitive);
        (await Rows(session, locked)).Length.ShouldBe(5);
        await transaction.RollbackAsync(CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A page that must not start over stops when it has its rows")]
    [InlineData("SELECT k FROM t WHERE f>=0 ORDER BY k LIMIT 1 FOR UPDATE")]
    [InlineData("SELECT k FROM t WHERE f>=0 ORDER BY k LIMIT 1 FOR UPDATE SKIP LOCKED")]
    [InlineData("SELECT k FROM t WHERE nextval('s')>0 ORDER BY k LIMIT 1")]
    public async Task ExecuteAsync_SinglePassPage_ShouldStopWithItsRows(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("single-pass-page", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE SEQUENCE s");

        // Act
        var rows = await Rows(session, sql);

        // Assert
        rows.Single()[0].ShouldBeOfType<int>().ShouldBe(1);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Matches at an even pace let a try read past its first limit")]
    [InlineData("SELECT k FROM t WHERE MOD(v,4)<1 ORDER BY k LIMIT 50")]
    [InlineData("SELECT DISTINCT k FROM t WHERE MOD(v,4)<1 ORDER BY k LIMIT 50")]
    [InlineData("SELECT k,SUM(v) FROM t WHERE MOD(v,4)<1 GROUP BY k ORDER BY k LIMIT 50")]
    [InlineData("SELECT t.k,o.w FROM t JOIN o ON o.id=t.v WHERE MOD(t.v,4)<1 ORDER BY t.k LIMIT 50")]
    [InlineData("SELECT DISTINCT t.k FROM t JOIN o ON o.id=t.v WHERE MOD(t.v,4)<1 ORDER BY t.k LIMIT 50")]
    [InlineData("SELECT DISTINCT t.k,o.w FROM t JOIN o ON o.id=t.v WHERE MOD(t.v,4)<1 ORDER BY t.k LIMIT 50")]
    [InlineData("SELECT t.k,SUM(o.w) FROM t JOIN o ON o.id=t.v WHERE MOD(t.v,4)<1 GROUP BY t.k ORDER BY t.k LIMIT 50")]
    [InlineData("SELECT k FROM t WHERE (SELECT w FROM o WHERE o.id=t.v)<1 ORDER BY k LIMIT 50")]
    [InlineData("SELECT k,(SELECT w FROM o WHERE o.id=t.v) FROM t WHERE MOD(v,4)<1 ORDER BY k LIMIT 50")]
    public async Task ExecuteAsync_EvenPace_ShouldFinishTheTry(string sql)
    {
        // Arrange. Every fourth row matches, so 50 matches take 200 rows. Without a match no try reads that many.
        await using var engine = SqlDatabaseEngine.Create("even-pace", new());
        await using var session = await SeedAsync(engine);
        await SeedOtherAsync(session);

        // Act
        string plan = await Plan(session, sql, analyze: true);
        var rows = await Rows(session, sql);

        // Assert
        plan.ShouldContain("try_abandoned=false", Case.Sensitive);
        rows.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe(Enumerable.Range(1, 50).Select(n => 4 * n));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A volatile function in a condition runs once for each row")]
    [InlineData("SELECT k FROM t WHERE mark_value(f)>0 ORDER BY k LIMIT 10")]
    [InlineData("SELECT k FROM t WHERE mark_value(f)>0 GROUP BY k ORDER BY k LIMIT 10")]
    [InlineData("SELECT t.k FROM t JOIN o ON o.id=t.v WHERE mark_value(t.f)>0 ORDER BY t.k LIMIT 10")]
    public async Task ExecuteAsync_VolatileCondition_ShouldRunOncePerRow(string sql)
    {
        // Arrange. The page never fills, so a read that may start over would.
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("volatile-condition");
        builder.Functions.Add(SqlScalarFunction.Create("mark_value", (long f) => { calls++; return f; }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await SeedAsync(engine);
        await SeedOtherAsync(session);

        // Act
        var rows = await Rows(session, sql);

        // Assert
        rows.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe([1, 8189, 8190, 8191, 8192]);
        calls.ShouldBe(8192);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A cached page that gives up its try keeps the values of its own statement")]
    [InlineData("SELECT @x,k FROM t WHERE f>0 ORDER BY k LIMIT 4")]
    [InlineData("SELECT @x,t.k FROM t JOIN o ON o.id=t.v WHERE t.f>0 ORDER BY t.k LIMIT 4")]
    public async Task ExecuteAsync_AbandonedCachedPage_ShouldUseItsOwnValues(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cached-page", new());
        await using var session = await SeedAsync(engine);
        await SeedOtherAsync(session);
        var hits = new List<bool>();
        session.Database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        foreach (int value in new[] { 7, 8, 9 })
        {
            // Act
            var rows = new List<(object?, object?)>();
            await using (var result = (await session.ExecuteAsync(sql, new Dictionary<string, object?> { ["x"] = value },
                CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>())
            {
                await foreach (var row in result!.GetRowsAsync(CancellationToken.None)) { rows.Add((row.GetValue(0), row.GetValue(1))); }
            }

            // Assert
            rows.ShouldBe([(value, 1), (value, 8189), (value, 8190), (value, 8191)]);
            session.LastStatementMetrics!.RecordsExamined.ShouldBeGreaterThan(8192L);
        }
        hits.ShouldBe([false, true, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The differential switch selects a separate cache entry for the same SQL")]
    public async Task ExecuteAsync_Switch_ShouldUseTheMatchingCachedPlan()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cached-try", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT k FROM t ORDER BY k LIMIT 10";
        var hits = new List<bool>();
        session.Database.PlanCache.Planned = (_, hit) => hits.Add(hit);

        // Act / Assert
        foreach (bool disabled in new[] { false, true, true, false })
        {
            session.Database.Catalog.DisableReadOrder = disabled;
            (await Rows(session, sql)).Select(row => row[0].ShouldBeOfType<int>()).ShouldBe(Enumerable.Range(1, 10));
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(disabled ? 8192L : 10L);
        }
        hits.ShouldBe([false, false, true, true]);
    }

    private SqlDatabaseEngine Limited(long bytes, bool files)
    {
        var options = new SqlDatabaseEngineOptions { StatementMemoryBudget = bytes };
        if (files)
        {
            options.TempDirectory = _folder;
            options.StatementTempSpaceQuota = 67108864;
        }
        var engine = SqlDatabaseEngine.Create("limited-try", options);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        return engine;
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(k INT NOT NULL,v INT NOT NULL,f INT NOT NULL)");
        await Execute(session, "CREATE INDEX tk ON t(k)");
        const string key = "1+MOD(n*7919,8192)";
        await Execute(session, $"INSERT INTO t SELECT {key},{key},CASE WHEN {key}=1 THEN 1 WHEN {key}>8188 THEN 2 ELSE 0 END" +
            " FROM GENERATE_SERIES(1,8192) s(n)");
        return session;
    }

    private static async Task SeedOtherAsync(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE o(id INT PRIMARY KEY,w INT NOT NULL)");
        await Execute(session, "INSERT INTO o SELECT n,MOD(n,4) FROM GENERATE_SERIES(1,8192) s(n)");
    }

    private static async Task<string> Plan(SqlDatabaseSession session, string sql, bool analyze = false)
        => string.Join(" ", (await Rows(session, (analyze ? "EXPLAIN ANALYZE " : "EXPLAIN ") + sql)).Select(row => row[5]));

    [Theory(DisplayName = "Cohesion Test [Sql] - An ordered DISTINCT can abandon its set for a file sort")]
    [InlineData(131072, false)]
    [InlineData(131072, true)]
    [InlineData(262144, false)]
    [InlineData(262144, true)]
    [InlineData(524288, false)]
    [InlineData(524288, true)]
    public async Task ExecuteAsync_DistinctJoin_ShouldPreserveSpillEligibility(int bytes, bool files)
    {
        // Arrange. These ten shapes order by only the first column of the duplicate key.
        await using var engine = Limited(bytes, files);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE r(id INT PRIMARY KEY,v INT)");
        await Execute(session, "INSERT INTO r SELECT n,MOD(n,17) FROM GENERATE_SERIES(0,299) s(n)");
        foreach (string table in new[] { "t", "tc" })
        {
            string primary = table == "t" ? " PRIMARY KEY" : "";
            string clustered = table == "t" ? "" : " CLUSTERED";
            await Execute(session, $"CREATE TABLE {table}(id INT{primary},a INT,b INT,c INT,s VARCHAR(40))");
            await Execute(session, $"CREATE{clustered} INDEX {table}_ab ON {table}(a,b)");
            await Execute(session, $"INSERT INTO {table} SELECT n,MOD(n*7919,300),MOD(n*31,977),MOD(n*104729,1009)," +
                "'text ' || CAST(MOD(n*13,5000) AS VARCHAR(12)) FROM GENERATE_SERIES(1,20000) s(n)");
            foreach (var (columns, left) in new[] { ("r.v", true), ("t.s,r.v", false), ("t.s,r.v", true),
                ("t.c", false), ("t.c", true) })
            {
                string join = left ? "LEFT JOIN r ON r.id=t.c" : "JOIN r ON r.id=t.a";
                string sql = $"SELECT DISTINCT t.a,{columns} FROM {table} t {join} ORDER BY t.a";

                // Act / Assert. Even the smallest full result exceeds the no-file grant.
                // A 128 KiB grant cannot open the sixteen-way sort either.
                if (files && bytes >= 262144)
                {
                    var rows = await Rows(session, sql);
                    var expected = Enumerable.Range(1, 20000).Select(n =>
                    {
                        int a = n * 7919 % 300, c = n * 104729 % 1009;
                        string? text = columns == "t.s,r.v" ? "text " + n * 13 % 5000 : null;
                        int? value = columns == "t.c" ? c : !left ? a % 17 : c < 300 ? c % 17 : null;
                        return (a, text, value);
                    }).ToHashSet();
                    rows.Length.ShouldBe(expected.Count, sql);
                    int previous = -1;
                    bool matches = true;
                    foreach (var row in rows)
                    {
                        int a = (int)row[0]!;
                        matches &= a >= previous && expected.Remove((a, row.Length == 3 ? (string?)row[1] : null, (int?)row[^1]));
                        previous = a;
                    }
                    matches.ShouldBeTrue(sql);
                    expected.Count.ShouldBe(0, sql);
                }
                else { await Refuses(session, sql, "CS05067"); }
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0, sql);
                session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0, sql);
                if (table == "tc" && columns == "t.c" && !left)
                {
                    (await Plan(session, sql)).ShouldContain("try_rows=unbounded", Case.Sensitive);
                    if (files && bytes >= 262144)
                    {
                        var analyzed = await Plan(session, sql, true);
                        analyzed.ShouldContain("try_abandoned=true", Case.Sensitive);
                        analyzed.ShouldContain("reason=memory", Case.Sensitive);
                    }
                }
            }
            // The same grant can still finish a small page in order, even without files.
            var page = await Rows(session, $"SELECT DISTINCT t.a,t.c FROM {table} t JOIN r ON r.id=t.a ORDER BY t.a LIMIT 50");
            page.Length.ShouldBe(50);
            page.Select(row => ((int)row[0]!, (int)row[1]!)).Distinct().Count().ShouldBe(50);
            page.ShouldAllBe(row => (int)row[0]! == 0);
            if (files && bytes == 262144) { await CheckDistinctGroupsAsync(session, table); }
        }
    }

    private static async Task CheckDistinctGroupsAsync(SqlDatabaseSession session, string table)
    {
        // Each a occurs with fifty distinct spellings of s. Each (a,b) occurs once.
        foreach (string page in new[] { "", " LIMIT 50" })
        {
            if (table == "tc" || page.Length != 0)
            {
                var rows = await Rows(session, $"SELECT a,COUNT(DISTINCT s) FROM {table} GROUP BY a ORDER BY a{page}");
                rows.Length.ShouldBe(page.Length == 0 ? 300 : 50);
                rows.ShouldAllBe(row => (long)row[1]! == 50L);
                var counts = await Rows(session,
                    $"SELECT a,COUNT(DISTINCT c),COUNT(DISTINCT s) FROM {table} GROUP BY a ORDER BY a DESC{page}");
                counts.Length.ShouldBe(rows.Length);
                counts.ShouldAllBe(row => ((long)row[1]! == 66L || (long)row[1]! == 67L) && (long)row[2]! == 50L);
            }
            var pairs = await Rows(session, $"SELECT a,b,COUNT(DISTINCT s) FROM {table} GROUP BY a,b ORDER BY a,b{page}");
            pairs.Length.ShouldBe(page.Length == 0 ? 20000 : 50);
            pairs.ShouldAllBe(row => (long)row[2]! == 1L);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - With three different grants the read choices agree with the reference plan")]
    [InlineData(2921, 1048576)]
    [InlineData(2921, 262144)]
    [InlineData(2921, 131072)]
    [InlineData(8261, 1048576)]
    [InlineData(8261, 262144)]
    [InlineData(8261, 131072)]
    public async Task ExecuteAsync_RandomPages_ShouldMatchReference(int seed, int bytes)
    {
        // Arrange
        var random = new Random(seed);
        await using var engine = Limited(bytes, true);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        // A disabled plan can run out of space even with files. Keep an unrestricted
        // copy so that a successful ordered page still has a reference in that case.
        await using var control = SqlDatabaseEngine.Create("reference", new());
        var copy = await control.CreateDatabaseAsync("db");
        copy.Catalog.DisableReadOrder = true;
        await using var reference = await copy.CreateSessionAsync(CancellationToken.None);
        await Setup("CREATE TABLE r(id INT PRIMARY KEY CLUSTERED,link INT)");
        await Setup("INSERT INTO r SELECT n,MOD(n+2,9) FROM GENERATE_SERIES(1,8) s(n)");
        int shorter = 0, compared = 0;
        for (int i = 0; i < 4; i++)
        {
            string table = "s" + i;
            var (a, b) = random.Next(2) == 0 ? ("a", "b") : ("b", "a");
            string first = a + Direction(), second = b + Direction();
            string ddl = (i == 0 ? "CREATE CLUSTERED" : "CREATE") + $" INDEX ix{i} ON {table}({first},{second})" +
                (i == 1 ? " INCLUDE(v,f)" : i == 2 ? " WHERE v>0" : "");
            await Setup($"CREATE TABLE {table}(a INT,b INT,v INT,f INT)");
            await Setup(ddl);
            await Setup($"INSERT INTO {table} SELECT NULLIF(MOD(n*{random.Next(13, 22)},11),0)," +
                $"NULLIF(MOD(n*{random.Next(16, 26)},13),0),MOD(n*{random.Next(3, 12)},17),MOD(n*19,4093)" +
                " FROM GENERATE_SERIES(1,4096) src(n)");
            string from = table;
            for (int joins = 0; joins <= 3; joins++)
            {
                if (joins != 0)
                {
                    string key = joins == 1 ? a : "r" + (joins - 1) + ".link";
                    from += (random.Next(2) == 1 ? " LEFT" : "") + $" JOIN r r{joins} ON {key}=r{joins}.id";
                }
                string keys = random.Next(2) == 0 ? $"{a},{b}" : $"{b},{a}";
                string filter = random.Next(2) == 0 ? " WHERE v>0 AND f<3" : " WHERE v>0 AND f<4000";
                string page = $" ORDER BY {first},{second} LIMIT {random.Next(1, 9)} OFFSET {random.Next(6)}";
                string grouped = $"SELECT {keys},SUM(v) FROM {from}{filter} GROUP BY {keys} HAVING COUNT(*)>={random.Next(1, 5)}";

                // Act / Assert. Every ORDER BY fixes the projected tuple, even among ties.
                foreach (string query in new[] { grouped, $"SELECT DISTINCT {keys} FROM {from}{filter}", $"SELECT {keys} FROM {from}{filter}" })
                {
                    string sql = query + page;
                    object?[][]? expected;
                    database.Catalog.DisableReadOrder = true;
                    try { expected = await Rows(session, sql); }
                    catch (SqlExecutionException error) when (error.Diagnostics[0].Code == "CS05067")
                    { expected = null; }
                    finally { database.Catalog.DisableReadOrder = false; }
                    long referenceReads = session.LastStatementMetrics!.RecordsExamined;
                    object?[][]? actual;
                    try { actual = await Rows(session, sql); }
                    catch (SqlExecutionException error) when (error.Diagnostics[0].Code == "CS05067")
                    {
                        expected.ShouldBeNull("Only the ordered plan refused " + sql);
                        actual = null;
                    }
                    session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0, sql);
                    session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0, sql);
                    if (actual is null) { continue; }
                    if (expected is null) { expected = await Rows(reference, sql); }
                    else if (session.LastStatementMetrics.RecordsExamined < referenceReads) { shorter++; }
                    compared++;
                    actual.Length.ShouldBe(expected.Length, sql);
                    for (int j = 0; j < actual.Length; j++)
                    {
                        actual[j].Select(cell => cell?.GetType()).ShouldBe(expected[j].Select(cell => cell?.GetType()), sql);
                        actual[j].ShouldBe(expected[j], sql);
                    }
                }
            }
        }
        compared.ShouldBeGreaterThanOrEqualTo(32);
        shorter.ShouldBeGreaterThan(0);

        async Task Setup(string sql)
        {
            await Execute(session, sql);
            await Execute(reference, sql);
        }

        string Direction() => (random.Next(2) == 0 ? " ASC" : " DESC") +
            (random.Next(2) == 0 ? " NULLS FIRST" : " NULLS LAST");
    }
}
