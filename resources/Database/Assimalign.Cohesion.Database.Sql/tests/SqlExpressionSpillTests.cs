using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A statement that holds arrays, SQL/JSON or regular expressions may move its rows to
/// temporary files. It keeps a share of its memory budget for those expressions.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlExpressionSpillTests : IDisposable
{
    private const long tight = 262144;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sql-expression-spill-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); } }

    [Theory(DisplayName = "Cohesion Test [Sql] - Expression spill: Should return the rows of a statement that fits in memory")]
    [InlineData("SELECT id,x FROM a ORDER BY f,id")]
    [InlineData("SELECT id,f FROM a ORDER BY x DESC NULLS LAST,id")]
    [InlineData("SELECT id,x[2],x[1:2],x || n,cardinality(x),f FROM a ORDER BY f,id LIMIT 900 OFFSET 7")]
    [InlineData("SELECT id,ARRAY[n,id] AS pair,f FROM a WHERE x @> ARRAY[3] OR n=ANY(x) OR id>9 ORDER BY pair DESC")]
    [InlineData("SELECT id,f FROM a ORDER BY JSON_VALUE(j,'$.v' RETURNING INT),id")]
    [InlineData("SELECT id,JSON_QUERY(j,'$.a[*]' WITH WRAPPER) AS q,j->>'t' AS t,f FROM a WHERE JSON_EXISTS(j,'$.a[*] ? (@>2)') ORDER BY f,id")]
    [InlineData("SELECT id,JSON_OBJECT('n': n, 'f': f) AS o,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,JSON_QUERY(j,'$.a[*] ? (@ > $v)' PASSING n%9 AS v WITH WRAPPER) AS q,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,REGEXP_REPLACE(f,'([a-f]+)[0-9]','<\\1>') AS r FROM a WHERE REGEXP_LIKE(f,'^[0-9a-z]+$') ORDER BY r,id")]
    [InlineData("SELECT DISTINCT x,f FROM a")]
    [InlineData("SELECT DISTINCT ON (n) n,x,f FROM a ORDER BY n,f,id")]
    [InlineData("SELECT x[1] AS k,COUNT(*) AS c,SUM(n) AS m,MAX(id) AS i FROM a GROUP BY x[1],f ORDER BY 1,3,4")]
    [InlineData("SELECT JSON_VALUE(j,'$.v' RETURNING INT) AS v,COUNT(*) AS c,SUM(n) AS m,MAX(id) AS i FROM a GROUP BY JSON_VALUE(j,'$.v' RETURNING INT),f ORDER BY 1,3,4")]
    [InlineData("SELECT f,COUNT(*) AS c FROM a WHERE JSON_VALUE(JSON_OBJECT('v': n, 'a': id RETURNING JSONB),'$.v' RETURNING INT)>=0 GROUP BY f ORDER BY f")]
    [InlineData("SELECT a.id,b.y,a.f FROM a JOIN b ON b.k=a.x[1] ORDER BY a.f,a.id,b.id")]
    [InlineData("SELECT a.id,b.y FROM a LEFT JOIN b ON b.y[1]=a.n AND JSON_VALUE(a.j,'$.v' RETURNING INT)>20 ORDER BY a.f,a.id,b.id")]
    [InlineData("SELECT x,f FROM a WHERE id%2=0 UNION SELECT y,s FROM b ORDER BY 2,1")]
    [InlineData("SELECT x,f FROM a EXCEPT ALL SELECT x,f FROM a WHERE x[1]>20 ORDER BY 2,1")]
    [InlineData("SELECT id,x,SUM(x[1]) OVER(PARTITION BY n%5 ORDER BY id) AS s,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY REGEXP_SUBSTR(f,'[a-z]') ORDER BY x,id) AS r,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY JSON_VALUE(j,'$.v' RETURNING INT) ORDER BY id) AS r,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY n%40 ORDER BY JSON_VALUE(j,'$.v' RETURNING INT),id) AS r,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,SUM(CAST(j->>'v' AS INT)) OVER(PARTITION BY n%40 ORDER BY id) AS s,f FROM a ORDER BY f,id")]
    [InlineData("WITH RECURSIVE r(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM r WHERE i<400) SELECT id,f FROM a WHERE id<(SELECT MAX(i) FROM r)*3 AND f IN (SELECT f FROM a WHERE cardinality(x || ARRAY[n,id])>3)")]
    [InlineData("WITH RECURSIVE r(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM r WHERE i<400) SELECT id,f FROM a WHERE cardinality(x || ARRAY[n,id,3,4,5,6,7,8])>3 AND id<(SELECT MAX(i) FROM r)*3 AND f IN (SELECT f FROM a)", 163840)]
    [InlineData("WITH q AS (SELECT id,x || id AS z,f FROM a) SELECT q.id,p.z,p.f FROM q JOIN q p ON p.id=q.id ORDER BY q.f,q.id", 327680)]
    [InlineData("SELECT id,f FROM a WHERE x[1] IN (SELECT y[2] FROM b) ORDER BY f,id")]
    [InlineData("SELECT id,f FROM a WHERE id NOT IN (SELECT y[1] FROM b WHERE y[1] IS NOT NULL) ORDER BY f,id")]
    [InlineData("SELECT id,x,(SELECT MAX(y[1]) FROM b) AS m,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,digits(n) AS d,f FROM a ORDER BY d,f,id")]
    [InlineData("SELECT id,SUM(digits(n)) OVER(PARTITION BY n%40 ORDER BY id) AS s,f FROM a ORDER BY f,id")]
    [InlineData("SELECT * FROM (SELECT id,x[1] AS i,f FROM a ORDER BY f DESC,id LIMIT 1000) d ORDER BY i,id")]
    public async Task ExecuteAsync_RowsOverBudget_ShouldMatchFittingStatement(string query, long budget = tight)
    {
        // Arrange
        bool function = query.Contains("digits(", StringComparison.Ordinal);
        await using var roomy = Create("roomy", 67108864);
        await using var small = Create("small", budget);
        await using var without = Create("without", budget, files: false);
        await using var expected = await SeedAsync(roomy, function: function);
        await using var actual = await SeedAsync(small, function: function);
        await using var refused = await SeedAsync(without, function: function);

        // Act
        var rows = await RowsAsync(expected, query);
        var spilled = await RowsAsync(actual, query);
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await RowsAsync(refused, query));

        // Assert
        rows.Count.ShouldBeGreaterThan(20);
        spilled.ShouldBe(rows);
        Spilled(expected).ShouldBeFalse();
        Spilled(actual).ShouldBeTrue();
        actual.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
        failure.Diagnostics[0].Code.ShouldBeOneOf("CS05067", "CS05079", "CS05094");
        foreach (var session in new[] { expected, actual, refused })
        { session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); }
        FileCount().ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Expression spill: Should read arrays and documents that are stored outside their rows")]
    public async Task ExecuteAsync_LargeValues_ShouldMatchFittingStatement()
    {
        // Arrange
        string[] queries =
        [
            "SELECT id,x[6000] AS v,cardinality(x) AS c,f FROM g ORDER BY f,id",
            "SELECT id,JSON_VALUE(j,'$.v' RETURNING INT) AS v,f FROM g ORDER BY f DESC,id",
            "SELECT p.id,p.x[2]+q.x[1] AS v,q.f FROM g p JOIN g q ON q.id=p.x[1] ORDER BY q.f,p.id",
            "SELECT id,x[5999:6001] AS v,RANK() OVER(PARTITION BY id%40 ORDER BY JSON_VALUE(j,'$.v' RETURNING INT),id) AS r,f FROM g ORDER BY f,id",
            "SELECT id,x,f FROM g WHERE id<60 ORDER BY x[6000],id",
        ];
        const int budget = 1048576;
        await using var roomy = Create("roomy", 67108864);
        await using var small = Create("small", budget);
        await using var expected = await SeedLargeAsync(roomy);
        await using var actual = await SeedLargeAsync(small);

        foreach (string query in queries)
        {
            // Act
            var rows = await RowsAsync(expected, query);
            var spilled = await RowsAsync(actual, query);

            // Assert
            rows.Count.ShouldBeGreaterThan(50, query);
            spilled.ShouldBe(rows, query);
            Spilled(actual).ShouldBeTrue(query);
            actual.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget, query);
            actual.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0, query);
            FileCount().ShouldBe(0, query);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Expression spill: Should write the rows of a statement that fits in memory")]
    [InlineData("INSERT INTO c SELECT id,f,x || n FROM a ORDER BY f,id")]
    [InlineData("INSERT INTO c SELECT id,f,x || n FROM a WHERE f IN (SELECT f FROM a) ORDER BY f,id")]
    [InlineData("INSERT INTO c SELECT id,f,x FROM a WHERE f IN (SELECT f FROM a WHERE cardinality(x || ARRAY[n,id])>3) AND EXISTS(SELECT 1 FROM b WHERE b.id=a.n)")]
    [InlineData("INSERT INTO c SELECT id,f,x || n FROM a UNION SELECT k,s,y FROM b")]
    [InlineData("INSERT INTO c SELECT a.id,a.f,b.y FROM a JOIN b ON b.k=a.x[1] ORDER BY a.f,a.id,b.id")]
    [InlineData("INSERT INTO c(id,v) SELECT q.i,q.g FROM a LEFT JOIN (SELECT id AS i,f AS g FROM a WHERE cardinality(x || ARRAY[n,id,3,4,5,6,7,8])>3) q ON q.g=a.f AND q.i=a.id", "c", 131072)]
    [InlineData("CREATE TABLE d AS SELECT id,f AS v,x || n AS z FROM a ORDER BY f,id", "d")]
    [InlineData("CREATE TABLE d AS SELECT id,f AS v,JSON_VALUE(j,'$.v' RETURNING INT) AS z FROM a ORDER BY f,id", "d")]
    [InlineData("CREATE TABLE d AS SELECT id,f AS v,g AS z FROM a ORDER BY f,id", "d")]
    public async Task ExecuteAsync_WriteOverBudget_ShouldMatchFittingStatement(string statement, string table = "c", long budget = tight)
    {
        // Arrange
        bool domain = statement.Contains("g AS z", StringComparison.Ordinal);
        await using var roomy = Create("roomy", 67108864);
        // An INSERT of a join does not stage the joined rows. With the default space for files they would not fit beside the join.
        await using var small = Create("small", budget, quota: 4 * budget);
        await using var expected = await SeedAsync(roomy, domain);
        await using var actual = await SeedAsync(small, domain);

        // Act
        var reference = await expected.ExecuteAsync(statement);
        long share = 0;
        SqlStatementMetrics.AfterMemoryReservation = (metrics, _) => share = Math.Max(share, metrics.Spill?.ExpressionReserve ?? 0);
        DatabaseResult result;
        try { result = await actual.ExecuteAsync(statement); }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        share.ShouldBe(budget / 8);
        Spilled(expected).ShouldBeFalse();
        Spilled(actual).ShouldBeTrue();
        actual.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        result.AffectedCount.ShouldBe(reference.AffectedCount);
        result.AffectedCount.ShouldBeGreaterThan(200);
        string content = $"SELECT id,z,v FROM {table}";
        (await RowsAsync(actual, content)).ShouldBe(await RowsAsync(expected, content));
        FileCount().ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Expression spill: Should report the error of a late row with the same code")]
    [InlineData("SELECT id,100/(id-1190+0*COALESCE(x[1],0)) AS v,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,JSON_VALUE(CASE WHEN id=1190 THEN '{\"v\":\"q\"}'::jsonb ELSE j END,'$.v' RETURNING INT ERROR ON ERROR) AS v,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,x,CAST(REGEXP_SUBSTR(CASE WHEN id=1190 THEN 'none' ELSE CAST(id AS TEXT) END,'[a-z0-9]+') AS INT) AS v,f FROM a ORDER BY f,id")]
    [InlineData("SELECT id,REGEXP_LIKE(f,CASE WHEN id=1190 THEN '(' ELSE '[a-z]' END) AS v,x,f FROM a ORDER BY f,id")]
    public async Task ExecuteAsync_LateRowFails_ShouldReportTheSameError(string query)
    {
        // Arrange
        await using var roomy = Create("roomy", 67108864);
        await using var small = Create("small", tight);
        await using var expected = await SeedAsync(roomy);
        await using var actual = await SeedAsync(small);

        // Act
        var reference = await Should.ThrowAsync<DatabaseException>(async () => await RowsAsync(expected, query));
        int appended = 0;
        SqlRowCollector.ObserveSpill = phase => { if (phase == "append") { appended++; } };
        DatabaseException failure;
        try { failure = await Should.ThrowAsync<DatabaseException>(async () => await RowsAsync(actual, query)); }
        finally { SqlRowCollector.ObserveSpill = null; }

        // Assert: rows were in files when the late row failed.
        appended.ShouldBeGreaterThan(100);
        failure.Diagnostics[0].Code.ShouldBe(reference.Diagnostics[0].Code);
        failure.Diagnostics[0].Message.ShouldBe(reference.Diagnostics[0].Message);
        failure.Diagnostics[0].Code.ShouldNotBeOneOf("CS05067", "CS05094");
        actual.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        FileCount().ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Expression spill: Should keep the charge of compiled patterns while the rows are in files")]
    public async Task ExecuteAsync_CompiledPatterns_ShouldStayChargedDuringSpill()
    {
        // Arrange. Every row compiles or finds one of eight patterns, which stay in the statement's cache.
        await using var small = Create("small", tight);
        await using var session = await SeedAsync(small);
        SqlStatementMetrics? statement = null;
        int observed = 0;
        long cached = 0, room = 0, reserve = 0;
        SqlStatementMetrics.AfterMemoryReservation = (metrics, _) => statement = metrics;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != "append" || statement?.Spill is not { } spill) { return; }
            observed++;
            var cache = SqlJsonPathExecution.RegexCacheFor(statement)!;
            cache.Count.ShouldBeGreaterThan(0);
            cached = Math.Max(cached, Charged(cache));
            (reserve, room) = (spill.ExpressionReserve, spill.ExpressionRoom);

            // Assert: the ledger holds the patterns beside the unused part of the share.
            reserve.ShouldBe(tight / 8);
            room.ShouldBeLessThan(reserve);
            statement.HashMemoryBytes.ShouldBeGreaterThanOrEqualTo(Charged(cache) + room);
            statement.HashMemoryBytes.ShouldBeLessThanOrEqualTo(tight);
        };
        try
        {
            // Act
            var rows = await RowsAsync(session, "SELECT id,REGEXP_COUNT(f,'[a-z]' || CAST(id%8 AS TEXT)) AS c,f FROM a ORDER BY f,id");
            rows.Count.ShouldBe(1200);
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; SqlRowCollector.ObserveSpill = null; }
        observed.ShouldBeGreaterThan(100);
        cached.ShouldBeGreaterThan(1024);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        FileCount().ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Expression spill: Should set a share aside only where temporary files may help")]
    [InlineData("SELECT id,x[1] AS i FROM a WHERE id<40 ORDER BY i,id", 67108864, tight / 8)]
    [InlineData("SELECT id,x[1] AS i FROM a WHERE id<40 ORDER BY i,id", 0, 0)]
    [InlineData("SELECT id,n AS i FROM a WHERE id<40 ORDER BY i,id", 67108864, 0)]
    [InlineData("SELECT x[1] AS i FROM a WHERE id=1", 67108864, tight / 8)]
    public async Task ExecuteAsync_FittingStatement_ShouldSetAsideOnlyWithFiles(string query, long quota, long expected)
    {
        // Arrange
        await using var small = Create("small", tight, quota);
        await using var session = await SeedAsync(small);
        long share = 0;
        SqlStatementMetrics? statement = null;
        SqlStatementMetrics.AfterMemoryReservation = (metrics, _) =>
        { statement = metrics; share = Math.Max(share, metrics.Spill?.ExpressionReserve ?? 0); };

        // Act
        List<string> rows;
        try { rows = await RowsAsync(session, query); }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        rows.Count.ShouldBeGreaterThan(0);
        share.ShouldBe(expected);
        (statement?.Spill?.ExpressionReserve ?? 0).ShouldBe(0);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        Spilled(session).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Expression spill: Should leave the whole budget to a query that cannot use files")]
    public async Task ExecuteAsync_OuterReference_ShouldSetNothingAside()
    {
        // Arrange
        await using var engine = Create("engine", 8388608);
        await using var session = await SeedAsync(engine);

        // Act
        var plain = await RowsAsync(session, "SELECT id,(SELECT s FROM b WHERE b.id=a.n%60) AS z,n AS v,f FROM a");
        long needed = session.LastStatementMetrics!.PeakHashMemoryBytes;
        var rows = await RowsAsync(session, "SELECT id,(SELECT s FROM b WHERE b.id=a.n%60) AS z,x[1] AS v,f FROM a");

        // Assert: 1/8 of the budget would be 1 MiB.
        rows.Count.ShouldBe(plain.Count);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThan(needed + 65536);
        needed.ShouldBeGreaterThan(65536);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Expression spill: Should let one document use the share and the rest of the budget")]
    public async Task ExecuteAsync_DocumentAboveSevenEighths_ShouldFit()
    {
        // Arrange
        await using var small = Create("small", tight);
        await using var session = await SeedAsync(small);

        // Act: a JSON text charges 12 bytes for each character.
        var rows = await RowsAsync(session,
            $"SELECT id,JSON_VALUE('{{\"v\":7,\"t\":\"{new string('x', 20000)}' || CAST(id AS TEXT) || '\"}}','$.v' RETURNING INT) AS v FROM a WHERE id<4 ORDER BY id DESC");

        // Assert
        rows.ShouldBe(["Int32:3|Int32:7", "Int32:2|Int32:7", "Int32:1|Int32:7"]);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeInRange((tight * 7 / 8) + 1, tight);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Expression spill: Should delete its files when the temporary space or the caller stops it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_StoppedSpill_ShouldReleaseFilesAndMemory(bool canceled)
    {
        // Arrange
        await using var small = Create("small", tight, quota: canceled ? 67108864 : 131072);
        await using var session = await SeedAsync(small);
        using var source = new CancellationTokenSource();
        int appended = 0;
        SqlRowCollector.ObserveSpill = phase => { if (canceled && phase == "append" && ++appended == 200) { source.Cancel(); } };

        // Act
        Exception? failure;
        try { failure = await Record.ExceptionAsync(async () => await RowsAsync(session, "SELECT id,x || n AS z,f FROM a ORDER BY f,id", source.Token)); }
        finally { SqlRowCollector.ObserveSpill = null; }

        // Assert
        if (canceled) { failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>(); }
        else { failure.ShouldBeAssignableTo<DatabaseException>().ShouldNotBeNull().Diagnostics[0].Code.ShouldBe("CK05002"); }
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        FileCount().ShouldBe(0);
        (await RowsAsync(session, "SELECT x[1] FROM a WHERE id=1")).Count.ShouldBe(1);
    }

    private SqlDatabaseEngine Create(string name, long budget, long quota = 67108864, bool files = true)
        => SqlDatabaseEngine.Create(name, files
            ? new() { StatementMemoryBudget = budget, TempDirectory = Path.Combine(_root, name), StatementTempSpaceQuota = quota }
            : new() { StatementMemoryBudget = budget });

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine, bool domain = false, bool function = false)
    {
        var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        // A checked domain or a SQL function in the catalog keeps some operators in memory, so only the tests that need one create it.
        if (domain) { await session.ExecuteAsync("CREATE DOMAIN guarded AS JSON CHECK(JSON_QUERY(VALUE,'$[*]' WITH WRAPPER) IS NOT NULL)"); }
        await session.ExecuteAsync($"CREATE TABLE a(id INT PRIMARY KEY,f VARCHAR(300),x INT[],j JSONB,n INT,g {(domain ? "guarded" : "JSON")})");
        if (function) { await session.ExecuteAsync("CREATE FUNCTION digits(n INT) RETURNS INT IMMUTABLE RETURN REGEXP_COUNT(CAST(n AS TEXT),'[1-5]')"); }
        await session.ExecuteAsync("CREATE TABLE b(id INT PRIMARY KEY,y INT[],k INT,s VARCHAR(200))");
        await session.ExecuteAsync("CREATE TABLE c(id INT,v VARCHAR(300),z INT[],CHECK(z IS NULL OR cardinality(z)<500))");
        var random = new Random(8);
        for (int first = 1; first <= 1200; first += 100)
        {
            var ids = Enumerable.Range(first, 100).ToArray();
            await session.ExecuteAsync("INSERT INTO a VALUES" + string.Join(',', ids.Select(id =>
                $"({id},'{random.Next(50):x2}{new string((char)('a' + random.Next(26)), random.Next(60, 260))}'," +
                (random.Next(12) == 0 ? "NULL" : $"'{{{string.Join(',', Enumerable.Range(0, random.Next(1, 12)).Select(_ => random.Next(60)))}}}'") +
                $",'{{\"a\":[{random.Next(9)},{random.Next(9)}],\"v\":{random.Next(90)},\"t\":\"{new string('t', random.Next(20))}\"}}',{random.Next(200)},'[{id}]')")));
        }
        await session.ExecuteAsync("INSERT INTO b VALUES" + string.Join(',', Enumerable.Range(1, 60).Select(id =>
            $"({id},'{{{random.Next(200)},{random.Next(60)}}}',{random.Next(60)},'s{id}')")));
        return session;
    }

    // Every array and document is larger than a page, so its row holds a pointer.
    private static async Task<SqlDatabaseSession> SeedLargeAsync(SqlDatabaseEngine engine)
    {
        var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE g(id INT PRIMARY KEY,f VARCHAR(1200),x INT[],j JSONB)");
        var random = new Random(9);
        for (int id = 1; id <= 500; id++)
        {
            int seed = random.Next(1000);
            await session.ExecuteAsync($"INSERT INTO g VALUES({id},'{random.Next(90)}{new string((char)('a' + random.Next(26)), 1100)}'," +
                $"'{{{1 + random.Next(500)},{string.Join(',', Enumerable.Range(seed, 5998 + random.Next(3)))}}}'," +
                $"'{{\"v\":{random.Next(90)},\"t\":\"{new string('t', 8200)}\"}}')");
        }
        return session;
    }

    private static async Task<List<string>> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken token = default)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(index => row.GetValue(index) switch
            {
                null => "<NULL>",
                Array array => $"{array.GetType().Name}({string.Join(',', array.Cast<object?>())})",
                var value => $"{value.GetType().Name}:{value}",
            })));
        }
        return rows;
    }

    private static bool Spilled(SqlDatabaseSession session)
        => SqlSortSpillMetrics.For(session.LastStatementMetrics!)?.Runs > 0 || SqlHashSpillMetrics.For(session.LastStatementMetrics!)?.Runs > 0;

    private int FileCount() => Directory.Exists(_root) ? Directory.GetFiles(_root, "*.ctmp", SearchOption.AllDirectories).Length : 0;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_reserved")]
    private static extern ref long ReservedBytes(SqlRegexCache cache);

    private static long Charged(SqlRegexCache cache) => ReservedBytes(cache);
}
