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
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks the input work of joined writes and locking reads independently of elapsed time.
/// </summary>
public sealed class SqlTargetReadTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("target-reads-");

    public void Dispose() => _temp.Delete(recursive: true);

    [Fact(DisplayName = "Cohesion Test [Sql] - Target reads: a small source drives a large target and queues stop at a grant")]
    public async Task ExecuteAsync_LargeTarget_ShouldReadOnlyTheChosenInputs()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("target-reads", new() { TempDirectory = _temp.FullName });
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Execute("CREATE TABLE l (id INT PRIMARY KEY, o_id INT, q INT, t VARCHAR(20))");
        await Execute("CREATE INDEX l_o ON l (o_id)");
        await Execute("CREATE TABLE o (id INT PRIMARY KEY, c INT, s VARCHAR(20))");
        await Execute("CREATE TABLE s (id INT PRIMARY KEY, o_id INT, q INT)");
        await Execute("INSERT INTO s VALUES (77,4,1),(78,4,2),(400001,5,3)");
        await Execute("CREATE TABLE one_row (id INT PRIMARY KEY, q INT)");
        await Execute("INSERT INTO one_row VALUES (77,1)");
        await Execute("INSERT INTO o SELECT n, n%100, 'o'||CAST(n AS VARCHAR(10)) FROM GENERATE_SERIES(1,20000) AS g(n)");
        for (int i = 1; i <= 400000; i += 10000)
        {
            await Execute("INSERT INTO l SELECT n,(n-1)/20+1,n%13,'t'||CAST(n AS VARCHAR(10)) " +
                $"FROM GENERATE_SERIES({i},{i + 9999}) AS g(n)");
        }

        // Act and assert. Each write sees the original target. Count visible input rows
        // separately from constraint lookups, rolled-back versions and stamp checks.
        const string update = "UPDATE l SET q=s.q FROM s WHERE l.id=s.id";
        const string merge = "MERGE INTO l USING s ON l.id=s.id ";
        const string change = "WHEN MATCHED THEN UPDATE SET q=s.q ";
        const string insert = "WHEN NOT MATCHED THEN INSERT (id,o_id,q) VALUES(s.id,1,s.q)";
        const string sample = "SELECT id,q FROM l WHERE id IN (77,78,400001) ORDER BY id";
        // No constant equality can supply the target key. There is one source
        // read and exactly one target read among the 400,000 rows.
        await Write("UPDATE l SET q=s.q FROM one_row s WHERE l.id=s.id", 1, 2, 1, sample, [[77,1],[78,0]]);
        await Write(update, 2, 5, 2, sample, [[77,1],[78,2]]);
        await Write("UPDATE l SET q=o.c FROM o WHERE l.o_id=o.id AND o.c<5", 20000, 40000, 20000,
            "SELECT COUNT(*) FROM l JOIN o ON l.o_id=o.id WHERE o.c<5 AND l.q=o.c", [[20000L]]);
        await Write("DELETE FROM l USING s WHERE l.id=s.id", 2, 5, 2, sample, []);
        await Write(merge + change, 2, 5, 2, sample, [[77,1],[78,2]]);
        await Write(merge + change + insert, 3, 5, 2, sample, [[77,1],[78,2],[400001,3]]);
        await Write(merge + insert, 1, 5, 0, sample, [[77,12],[78,0],[400001,3]]);
        // Every target needs a match check. The hash reads all three source rows once.
        await Write(merge + "WHEN NOT MATCHED BY SOURCE AND l.q>1000000 THEN DELETE", 0, 400003, 0,
            "SELECT COUNT(*) FROM l", [[400000L]]);

        const string join = "SELECT o.id,l.id FROM o JOIN l ON l.o_id=o.id WHERE o.id=5 FOR UPDATE";
        var page = Enumerable.Range(81, 20).Select(id => new object?[] { 5, id }).ToArray();
        await Lock(join, 21, page);
        await Lock(join + " OF o", 21, page);
        await Lock("SELECT o.id,p.id FROM o JOIN o AS p ON p.id=o.c WHERE o.id=5 FOR UPDATE", 2, [[5,5]]);
        const string claim = " LIMIT 1 FOR UPDATE SKIP LOCKED";
        await Lock("SELECT id FROM l WHERE q<1000000 ORDER BY id" + claim, 1, [[1]]);
        await Lock("SELECT id FROM l" + claim, 1, [[1]]);
        await Lock("SELECT id FROM l WHERE o_id=5 ORDER BY id" + claim, 20, [[81]]);

        async Task<DatabaseResult> Execute(string sql) => await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

        async Task Write(string sql, int count, int reads, int targets, string check, object?[][] expected)
        {
            await Execute("BEGIN");
            (await Execute(sql)).AffectedCount.ShouldBe(count, sql);
            var metrics = session.LastStatementMetrics!;
            metrics.DmlAssociationRowReads.ShouldBe(reads, sql);
            metrics.PeakDmlTargetRows.ShouldBe(targets, sql);
            (await RowsAsync(session, check)).ShouldBe(expected, sql);
            await Execute("ROLLBACK");
        }

        async Task Lock(string sql, int reads, object?[][] expected)
        {
            await Execute("BEGIN");
            var rows = await RowsAsync(session, sql);
            rows.OrderBy(row => row[^1]).ToArray().ShouldBe(expected, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads, sql);
            await Execute("ROLLBACK");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Joined writes: a target without an index is hashed beside a recursive source")]
    public async Task ExecuteAsync_RecursiveSource_ShouldCompareOnlyEqualKeys()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("recursive-source", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string recursion = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r WHERE n<100) ";
        foreach (var sql in new[]
        {
            "CREATE TABLE t (id INT, q INT)",
            "INSERT INTO t SELECT n,0 FROM GENERATE_SERIES(1,2000) AS g(n)",
            $"CREATE VIEW v AS {recursion}SELECT n FROM r",
        }) { await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }

        // Act and assert. A write reads its whole join. A loop would compare 200,000 pairs.
        foreach (var (with, s) in new[] { (recursion, "r"), ("", "v") })
        {
            await Write($"{with}UPDATE t SET q={s}.n FROM {s} WHERE t.id={s}.n", 100);
            await Write($"{with}DELETE FROM t USING {s} WHERE t.id={s}.n", 100);
        }
        await Write("MERGE INTO t USING v ON t.id=v.n WHEN MATCHED THEN UPDATE SET q=v.n", 100);
        await Write("MERGE INTO t USING v ON t.id=v.n WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT (id) VALUES (v.n)", 100);
        await Write("MERGE INTO t USING v ON t.id=v.n WHEN NOT MATCHED BY SOURCE THEN DELETE", 1900);

        async Task Write(string sql, int count)
        {
            await session.ExecuteAsync("BEGIN", cancellationToken: CancellationToken.None);
            (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(count, sql);
            session.LastStatementMetrics!.JoinCandidatePairs.ShouldBe(100, sql);
            await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Joined writes: a source that is a query uses the memory and the temporary files of its SELECT")]
    [InlineData("UPDATE t SET v=x.v FROM (SELECT a.id,b.v FROM a JOIN b ON a.k=b.id) AS x WHERE t.id=x.id AND t.v<3", 10000, 9998)]
    [InlineData("WITH x AS (SELECT a.id,b.v FROM a JOIN b ON a.k=b.id) UPDATE t SET v=x.v FROM x WHERE t.id=x.id AND t.v<3", 10000, 9998)]
    [InlineData("MERGE INTO t USING (SELECT a.id,b.v FROM a JOIN b ON a.k=b.id) AS x ON t.id=x.id AND t.v<3 " +
        "WHEN MATCHED THEN UPDATE SET v=x.v", 10000, 9998)]
    [InlineData("UPDATE t SET v=x.n FROM (SELECT a.k,COUNT(*) AS n FROM a JOIN b ON a.k=b.id GROUP BY a.k) AS x WHERE t.id=x.k AND t.v<3", 1, 1)]
    [InlineData("UPDATE t SET v=x.r FROM (SELECT id,RANK() OVER (ORDER BY k) AS r FROM a) AS x WHERE t.id=x.id AND t.v<3", 5000, 4999)]
    [InlineData("DELETE FROM t USING (SELECT a.id FROM a JOIN b ON a.k=b.id) AS x WHERE t.id=x.id AND t.v<3", null, null)]
    [InlineData("UPDATE t SET v=x.id+6 FROM (SELECT id FROM a UNION SELECT id FROM b) AS x WHERE t.id=x.id AND t.v<3", 7, 8)]
    [InlineData("DELETE FROM t USING (SELECT id FROM a UNION SELECT id FROM b) AS x WHERE t.id=x.id AND t.v<3", null, null)]
    [InlineData("MERGE INTO t USING (SELECT id FROM a UNION SELECT id FROM b) AS x ON t.id=x.id AND t.v<3 " +
        "WHEN MATCHED THEN UPDATE SET v=x.id+6", 7, 8)]
    [InlineData("WITH x AS (SELECT id FROM a ORDER BY k LIMIT 5000) DELETE FROM t USING x WHERE t.id=x.id AND t.v<3", null, null)]
    public async Task ExecuteAsync_SourceQuery_ShouldNeedNoMoreThanItsSelect(string sql, int? first, int? second)
    {
        // Arrange. The rows of the source alone do not fit.
        await using var engine = SqlDatabaseEngine.Create("source-query", new()
        { StatementMemoryBudget = 262144, TempDirectory = _temp.FullName });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        foreach (var setup in new[]
        {
            "CREATE TABLE t (id INT PRIMARY KEY, v BIGINT)", "CREATE TABLE a (id INT, k INT)", "CREATE TABLE b (id INT, v INT)",
            "INSERT INTO t SELECT n,n FROM GENERATE_SERIES(1,5000) AS g(n)",
            "INSERT INTO a SELECT n,5001-n FROM GENERATE_SERIES(1,5000) AS g(n)",
            "INSERT INTO b SELECT n,n*2 FROM GENERATE_SERIES(1,5000) AS g(n)"
        }) { await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None); }

        // Act
        long affected = (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None)).AffectedCount;

        // Assert
        var metrics = session.LastStatementMetrics!;
        affected.ShouldBe(2);
        metrics.Spill.ShouldNotBeNull();
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.HashMemoryBytes.ShouldBe(0);
        Directory.GetFiles(engine.TempSpace!.DirectoryPath, "*.ctmp").ShouldBeEmpty();
        object?[][] changed = first is null ? [] : [[1, (long)first], [2, (long)second!]];
        (await RowsAsync(session, "SELECT id,v FROM t WHERE id<4 ORDER BY id")).ShouldBe([.. changed, [3, 3L]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Locking join: a condition with JSON, ARRAY or REGEXP leaves the join its temporary files")]
    [InlineData("json_value(s.j,'$.a')<>'x'")]
    [InlineData("CARDINALITY(ARRAY[t.id,s.id])=2")]
    [InlineData("NOT (t.p ~ '^z')")]
    public async Task ExecuteAsync_ExpressionMemory_ShouldKeepTheFilesOfTheLockingJoin(string condition)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lock-expressions", new()
        { StatementMemoryBudget = 524288, TempDirectory = _temp.FullName });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        foreach (var sql in new[]
        {
            "CREATE TABLE t (id INT, p VARCHAR(20))",
            "CREATE TABLE s (id INT, j JSON)",
            "INSERT INTO t SELECT n,'p'||CAST(n AS VARCHAR(10)) FROM GENERATE_SERIES(1,5000) AS g(n)",
            "INSERT INTO s SELECT n,CAST('{\"a\":\"'||CAST(n AS VARCHAR(10))||'\"}' AS JSON) FROM GENERATE_SERIES(1,5000) AS g(n)",
            "BEGIN"
        }) { await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }

        // Act
        var rows = await RowsAsync(session, $"SELECT t.id FROM t JOIN s ON t.id=s.id WHERE t.id%1000=0 AND {condition} FOR UPDATE OF t");

        // Assert
        SqlHashSpillMetrics.For(session.LastStatementMetrics!)!.Runs.ShouldBeGreaterThan(0);
        rows.OrderBy(r => r[0]).ToArray().ShouldBe(new object?[][] { [1000],[2000],[3000],[4000],[5000] });
        await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Only SQL columns participate in stars, names and common join columns")]
    public async Task ExecuteAsync_HiddenCells_ShouldPreserveNamesAndValues()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lock-names", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        foreach (var sql in new[]
        {
            "CREATE TABLE d(id INT, location INT, writer INT, calculated INT GENERATED ALWAYS AS (writer+1) VIRTUAL)",
            "INSERT INTO d(id,location,writer) VALUES(1,2,3)",
            "ALTER TABLE d ADD COLUMN extra INT DEFAULT 6",
            "CREATE TABLE u(id INT,z INT)",
            "INSERT INTO u VALUES (1,7)",
            "BEGIN"
        }) { await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }

        // Act and assert. Revisit a version written by this transaction. The source
        // in the correlated predicate follows both the generated and defaulted cells.
        (await RowsAsync(session, "SELECT *,d.*,u.* FROM d NATURAL JOIN u FOR SHARE"))
            .ShouldHaveSingleItem().ShouldBe([1,2,3,4,6,7,1,2,3,4,6,1,7]);
        const string write = "UPDATE d SET writer=(SELECT z FROM u WHERE u.id=d.id) FROM u AS q " +
            "WHERE q.id=d.id AND EXISTS (SELECT 1 FROM u WHERE u.z=q.z) RETURNING *";
        (await RowsAsync(session, write)).ShouldHaveSingleItem().ShouldBe([1,2,7,8,6,1,7]);
        (await RowsAsync(session, "SELECT * FROM d JOIN u USING(id) FOR UPDATE"))
            .ShouldHaveSingleItem().ShouldBe([1,2,7,8,6,7]);
        foreach (string sql in new[]
        {
            "SELECT u.location FROM d JOIN u USING(id) FOR SHARE",
            "UPDATE u SET z=u.writer FROM d WHERE u.id=d.id",
            "DELETE FROM u USING d WHERE u.id=d.id RETURNING u.location",
            "MERGE INTO u USING d ON u.id=d.id WHEN MATCHED THEN DELETE RETURNING u.writer"
        })
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01015", sql);
        }
        await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A present all-NULL source still selects MATCHED and owns one sequence scope")]
    public async Task ExecuteAsync_NullSource_ShouldDistinguishAnAbsentRow()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("merge-presence", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        foreach (var sql in new[]
        {
            "CREATE TABLE t(id INT, v INT, w INT)", "INSERT INTO t VALUES (1,0,0),(2,0,0),(3,0,0)",
            "CREATE TABLE s(v INT)", "INSERT INTO s VALUES (NULL)", "CREATE SEQUENCE seq", "BEGIN"
        }) { await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }

        // Act
        var result = await RowsAsync(session, "MERGE INTO t USING s ON t.id<3 " +
            "WHEN MATCHED AND t.id=2 THEN DO NOTHING WHEN MATCHED AND s.v=7 THEN DELETE " +
            "WHEN MATCHED THEN UPDATE SET v=NEXT VALUE FOR seq,w=NEXT VALUE FOR seq " +
            "WHEN NOT MATCHED BY SOURCE THEN DELETE RETURNING t.id,t.v,t.w,merge_action()");

        // Assert
        result.OrderBy(r => r[0]).ToArray().ShouldBe(new object?[][] { [1,1,1,"UPDATE"],[3,0,0,"DELETE"] });
        (await RowsAsync(session, "SELECT NEXT VALUE FOR seq")).ShouldHaveSingleItem().ShouldBe([2L]);
        (await RowsAsync(session, "SELECT * FROM t ORDER BY id")).ShouldBe(new object?[][] { [1,1,1],[2,0,0] });
        await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LockRows: projection releases the input cells it consumes")]
    public async Task ExecuteAsync_ProjectedLocks_ShouldFitAlongsideTheRemainingFrames()
    {
        // Arrange. Seed 713009, case 734. All 353 locks and the output fit together.
        // Keeping the consumed cells of all the sort rows as well exceeds the grant.
        await using var engine = SqlDatabaseEngine.Create("lock-project", new()
        { StatementMemoryBudget = 262144, TempDirectory = _temp.FullName });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        foreach (var sql in new[]
        {
            "CREATE TABLE w(id INT PRIMARY KEY, a INT, b INT, s VARCHAR(20), c INT NOT NULL)",
            "INSERT INTO w SELECT n,CASE WHEN n%11=0 THEN NULL ELSE n*7%40 END," +
                "CASE WHEN n%17=0 THEN NULL ELSE n*13%60 END," +
                "CASE WHEN n%13=0 THEN NULL ELSE 's'||CAST(n*3%50 AS VARCHAR(8)) END,n%100 " +
                "FROM GENERATE_SERIES(1,400) AS g(n)",
            "BEGIN"
        }) { await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }
        const string query = "SELECT id,id,a,b,s,c FROM w WHERE b>=4 ORDER BY a,id";
        var expected = await RowsAsync(session, query);

        // Act
        var rows = await RowsAsync(session, query + " FOR UPDATE SKIP LOCKED");

        // Assert
        rows.Length.ShouldBe(353);
        rows.ShouldBe(expected);
        session.LastStatementMetrics!.PlainSelectMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LockRows: sorted temporary runs keep row locations and pass a locked head")]
    public async Task ExecuteAsync_SpilledQueue_ShouldLockTheFirstAvailableRow()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("queue-sort", new()
        { StatementMemoryBudget = 262144, TempDirectory = _temp.FullName });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var first = await db.CreateSessionAsync(CancellationToken.None);
        await using var next = await db.CreateSessionAsync(CancellationToken.None);
        await first.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, v INT)", cancellationToken: CancellationToken.None);
        await first.ExecuteAsync("INSERT INTO t SELECT n,5001-n FROM GENERATE_SERIES(1,5000) AS g(n)", cancellationToken: CancellationToken.None);
        await first.ExecuteAsync("BEGIN", cancellationToken: CancellationToken.None);
        await next.ExecuteAsync("BEGIN", cancellationToken: CancellationToken.None);

        // Act and assert
        const string claim = "SELECT id FROM t ORDER BY v LIMIT 1 FOR UPDATE SKIP LOCKED";
        (await RowsAsync(first, claim)).ShouldHaveSingleItem().ShouldBe([5000]);
        (await RowsAsync(next, claim)).ShouldHaveSingleItem().ShouldBe([4999]);
        var metrics = next.LastStatementMetrics!;
        metrics.RecordsExamined.ShouldBe(5000);
        SqlSortSpillMetrics.For(metrics)!.Runs.ShouldBeGreaterThan(0);
        (await RowsAsync(first, "SELECT id FROM t WHERE id=4999 FOR SHARE SKIP LOCKED")).ShouldBeEmpty();
        await next.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
        await first.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A spilled MERGE build preserves target locations through the memory handoff")]
    public async Task ExecuteAsync_SpilledTarget_ShouldChangeOnlySelectedRows()
    {
        // Arrange. The source drives a hash build of the target. Select a row from
        // the exported prefix and another that entered the run after handoff.
        await using var engine = SqlDatabaseEngine.Create("merge-spill", new()
        { StatementMemoryBudget = 262144, TempDirectory = _temp.FullName });
        SqlExecutionBudget.UseDefaultParseLimit(engine);
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        foreach (string table in new[] { "t", "s" })
        {
            await session.ExecuteAsync($"CREATE TABLE {table}(id INT, v INT)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync($"INSERT INTO {table} SELECT n,n FROM GENERATE_SERIES(1,5000) AS g(n)",
                cancellationToken: CancellationToken.None);
        }

        // Act
        var rows = await RowsAsync(session, "MERGE INTO t USING s ON t.id=s.id " +
            "WHEN MATCHED AND t.id IN (2,4955) THEN UPDATE SET v=-s.v RETURNING t.id,t.v");

        // Assert
        var metrics = session.LastStatementMetrics!;
        SqlHashSpillMetrics.For(metrics)!.Runs.ShouldBeGreaterThan(0);
        metrics.PeakDmlTargetRows.ShouldBe(2);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.DmlAssociationRowReads.ShouldBe(10000);
        rows.OrderBy(r => r[0]).ToArray().ShouldBe(new object?[][] { [2,-2],[4955,-4955] });
        (await RowsAsync(session, "SELECT id,v FROM t WHERE v<0 ORDER BY id")).ShouldBe(rows.OrderBy(r => r[0]).ToArray());
    }

    internal static async Task<object?[][]> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        { rows.Add(Enumerable.Range(0, result.Columns.Count).Select(row.GetValue).ToArray()); }
        return rows.ToArray();
    }
}
