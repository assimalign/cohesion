using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Reads a recursive query that never stops by itself, from each place where the reader ends it.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlRecursiveEndlessTests
{
    private const long mostCandidates = 20_000;

    /// <summary>
    /// The text after the endless query r(n) = 1, 2, 3 ..., and the rows it gives.
    /// </summary>
    public static TheoryData<string, string> Readers => new()
    {
        { "SELECT n FROM r LIMIT 3", "1|2|3" },
        { "SELECT n FROM r LIMIT 2 OFFSET 4", "5|6" },
        { "SELECT DISTINCT n FROM r LIMIT 3", "1|2|3" },
        { "SELECT n FROM r WHERE n > 7 LIMIT 2", "8|9" },
        { "SELECT n FROM r LIMIT 0", "" },
        // A join that reads the endless query first.
        { "SELECT r.n,t.id FROM r CROSS JOIN t LIMIT 2", "1,1|1,2" },
        { "SELECT r.n,t.id FROM r JOIN t ON t.id=r.n LIMIT 3", "1,1|2,2|3,3" },
        { "SELECT r.n,t.k FROM r JOIN t ON t.k=r.n AND t.id>4 LIMIT 3", "1,1|2,2|3,3" },
        { "SELECT r.n,t.id FROM r LEFT JOIN t ON t.id=r.n+7 LIMIT 3", "1,8|2,|3," },
        { "SELECT r.n,t.id FROM r JOIN t ON t.id=r.n WHERE t.k=2 LIMIT 2", "2,2|6,6" },
        { "SELECT r.n,u.s FROM r JOIN t ON t.id=r.n JOIN u ON u.k=t.k LIMIT 3", "1,k1|2,k2|3,k3" },
        { "SELECT r.n,d.id FROM r JOIN (SELECT a.id FROM t a JOIN t b ON a.k=b.k WHERE b.id=1) d ON d.id=r.n LIMIT 2", "1,1|5,5" },
        { "SELECT r.n,d.k,d.c FROM r JOIN (SELECT k,COUNT(*) AS c FROM t GROUP BY k) d ON d.k=r.n LIMIT 2", "1,1,2|2,2,2" },
        { "SELECT r.n,v.x FROM r JOIN (VALUES (2),(4)) v(x) ON v.x=r.n LIMIT 2", "2,2|4,4" },
        { "SELECT r.n,g.x FROM r JOIN generate_series(3,5) g(x) ON g.x=r.n LIMIT 3", "3,3|4,4|5,5" },
        // A join that reads another input first.
        { "SELECT t.id,r.n FROM t CROSS JOIN r LIMIT 3", "1,1|1,2|1,3" },
        { "SELECT t.id,r.n FROM t JOIN r ON r.n=t.id LIMIT 1", "1,1" },
        { "SELECT t.id,r.n FROM t LEFT JOIN r ON r.n>t.id LIMIT 2", "1,2|1,3" },
        { "SELECT t.id,u.s,r.n FROM t JOIN u ON u.k=t.k JOIN r ON r.n>=t.id LIMIT 2", "1,k1,1|1,k1,2" },
        { "SELECT t.id,r.n FROM t RIGHT JOIN r ON r.n=t.id LIMIT 10", "1,1|2,2|3,3|4,4|5,5|6,6|7,7|8,8|,9|,10" },
        { "SELECT a.n,b.n FROM r a CROSS JOIN r b LIMIT 2", "1,1|1,2" },
        { "SELECT a.n,b.n FROM r a JOIN r b ON b.n=a.n LIMIT 1", "1,1" },
        // An input without a row, read first, ends the join before the endless query is read.
        { "SELECT r.n FROM none JOIN r ON r.n=none.id", "" },
        { "SELECT r.n FROM none CROSS JOIN r", "" },
        { "SELECT r.n FROM none LEFT JOIN r ON r.n=none.id", "" },
        { "SELECT r.n FROM (SELECT id FROM t WHERE id>100) d JOIN r ON r.n=d.id", "" },
        { "SELECT r.n FROM t JOIN u ON u.k=t.k AND u.s='none' JOIN r ON r.n=t.id", "" },
        // A subquery ends the endless query at the row that decides.
        { "SELECT id FROM t WHERE EXISTS (SELECT 1 FROM r WHERE r.n=t.id*2) ORDER BY id LIMIT 3", "1|2|3" },
        { "SELECT COUNT(*) FROM t WHERE EXISTS (SELECT 1 FROM r WHERE n>5)", "8" },
        { "SELECT COUNT(*) FROM t WHERE NOT EXISTS (SELECT 1 FROM r WHERE r.n>t.id)", "0" },
        { "SELECT (SELECT n FROM r LIMIT 1 OFFSET 3)", "4" },
        { "SELECT id,(SELECT n FROM r WHERE n>t.id*2 LIMIT 1) FROM t WHERE id<3 ORDER BY id", "1,3|2,5" },
        { "SELECT id FROM t WHERE id IN (SELECT n FROM r LIMIT 3) ORDER BY id", "1|2|3" },
        { "SELECT t.id FROM t JOIN u ON u.k=t.k WHERE EXISTS (SELECT 1 FROM r WHERE r.n=t.id) ORDER BY t.id LIMIT 2", "1|2" },
        // A derived table, a second WITH entry, LATERAL and a set operation keep the demand of their reader.
        { "SELECT n FROM (SELECT n FROM r) d LIMIT 2", "1|2" },
        { "SELECT n FROM (SELECT n FROM r LIMIT 3) d ORDER BY n DESC", "3|2|1" },
        { "SELECT d.n,t.k FROM (SELECT n FROM r) d JOIN t ON t.id=d.n LIMIT 2", "1,1|2,2" },
        { "SELECT t.id,d.n FROM t CROSS JOIN LATERAL (SELECT n FROM r WHERE n>t.id LIMIT 1) d ORDER BY t.id LIMIT 2", "1,2|2,3" },
        { "(SELECT n FROM r) UNION ALL (SELECT id FROM t) LIMIT 2", "1|2" },
        { "(SELECT id FROM t WHERE id=1) UNION ALL (SELECT n FROM r) LIMIT 3", "1|1|2" },
        { "SELECT n FROM r UNION SELECT id FROM t LIMIT 2", "1|2" },
        { "SELECT k,COUNT(*) FROM (SELECT n%2 AS k FROM r LIMIT 5) d GROUP BY k ORDER BY k", "0,2|1,3" },
        { "SELECT n,ROW_NUMBER() OVER (ORDER BY n DESC) FROM (SELECT n FROM r LIMIT 2) d ORDER BY n", "1,2|2,1" },
        // The endless query beside a statement that never reads it.
        { "SELECT t.id FROM t JOIN u ON u.k=t.k WHERE u.s='k1' ORDER BY t.id", "1|5" },
        { "SELECT COUNT(*) FROM t", "8" },
        { "SELECT t.id,(SELECT MAX(k) FROM u) FROM t WHERE t.id=2", "2,4" },
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - Endless recursion: Should end where its reader ends")]
    [MemberData(nameof(Readers))]
    public async Task Execute_EndlessRecursion_ShouldEndWithItsReader(string reader, string expected)
    {
        foreach (bool indexed in new[] { false, true })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("recursive-endless", new());
            await using var session = await OpenAsync(engine, indexed);

            // Act
            string actual = await RunAsync(session, "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) " + reader);

            // Assert
            actual.ShouldBe(expected, $"Indexes: {indexed}");
        }
    }

    /// <summary>
    /// Statements that hold their own endless recursion.
    /// </summary>
    public static TheoryData<string, string> Statements => new()
    {
        // The recursive term joins what reads no recursive query.
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT r.n+one.v FROM r JOIN one ON one.k=1) SELECT n FROM r LIMIT 3", "1|2|3" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT r.n+one.v FROM r CROSS JOIN one) SELECT n FROM r LIMIT 3", "1|2|3" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT r.n+one.v FROM one JOIN r ON one.k=1) SELECT n FROM r LIMIT 3", "1|2|3" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT t.id%8+1 FROM r JOIN t ON t.id=r.n) SELECT n FROM r LIMIT 10", "1|2|3|4|5|6|7|8|1|2" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT t.id%8+1 FROM t JOIN r ON t.id=r.n) SELECT n FROM r LIMIT 10", "1|2|3|4|5|6|7|8|1|2" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT COALESCE(t.id,0)+1 FROM r LEFT JOIN t ON t.id=r.n) SELECT n FROM r LIMIT 10", "1|2|3|4|5|6|7|8|9|1" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT r.n+1 FROM r JOIN t ON t.id=1 JOIN u ON u.k=t.k) SELECT n FROM r LIMIT 3", "1|2|3" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION SELECT r.n+one.v FROM r JOIN one ON one.k=1) SELECT n FROM r LIMIT 3", "1|2|3" },
        // Two endless queries in one statement, and one that reads the other.
        { "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a), b(m) AS (SELECT 10 UNION ALL SELECT m+10 FROM b) SELECT a.n,b.m FROM a CROSS JOIN b LIMIT 2", "1,10|1,20" },
        { "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a), b(m) AS (SELECT 10 UNION ALL SELECT b.m+a.n FROM b JOIN a ON a.n>0) SELECT m FROM b LIMIT 3", "10|11|12" },
        { "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a), b AS (SELECT n*2 AS m FROM a) SELECT m FROM b LIMIT 2", "2|4" },
        { "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a), b AS (SELECT n*2 AS m FROM a) SELECT x.m,y.m FROM b x JOIN b y ON x.m=y.m LIMIT 1", "2,2" },
        { "WITH RECURSIVE a(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM a), c AS (SELECT id,k FROM t WHERE k=1) SELECT a.n,c.id FROM a JOIN c ON c.id=a.n LIMIT 2", "1,1|5,5" },
        // A view that holds it.
        { "SELECT n FROM endless LIMIT 2", "1|2" },
        { "SELECT e.n,t.k FROM endless e JOIN t ON t.id=e.n LIMIT 2", "1,1|2,2" },
        { "SELECT t.id,e.n FROM t JOIN endless e ON e.n=t.id LIMIT 1", "1,1" },
        { "SELECT COUNT(*) FROM t WHERE EXISTS (SELECT 1 FROM endless e WHERE e.n=t.id)", "8" },
        { "SELECT n FROM (SELECT n FROM endless LIMIT 3) d ORDER BY n DESC", "3|2|1" },
        // A write that reads it.
        { "INSERT INTO target WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) SELECT n,n*2 FROM r LIMIT 2 RETURNING id,v", "1,2|2,4" },
        { "INSERT INTO target WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) SELECT t.id,r.n FROM r JOIN t ON t.id=r.n LIMIT 2 RETURNING id,v", "1,1|2,2" },
        { "INSERT INTO target SELECT n,n FROM endless LIMIT 1 RETURNING id,v", "1,1" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) UPDATE one SET v=d.n FROM (SELECT n FROM r LIMIT 1 OFFSET 4) d WHERE one.k=1 RETURNING v", "5" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) DELETE FROM t WHERE id IN (SELECT n FROM r LIMIT 2) RETURNING id", "1|2" },
        { "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) UPDATE t SET k=0 WHERE EXISTS (SELECT 1 FROM r WHERE r.n=t.id*3) AND id<3 RETURNING id,k", "1,0|2,0" },
        { "MERGE INTO one USING (SELECT n FROM endless LIMIT 2) s ON one.k=s.n WHEN MATCHED THEN UPDATE SET v=9 WHEN NOT MATCHED THEN INSERT (k,v) VALUES(s.n,7) RETURNING k,v", "1,9|2,7" },
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - Endless recursion: Should end in each kind of statement")]
    [MemberData(nameof(Statements))]
    public async Task Execute_EndlessRecursionInStatement_ShouldEnd(string sql, string expected)
    {
        foreach (bool indexed in new[] { false, true })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("recursive-endless", new());
            await using var session = await OpenAsync(engine, indexed);

            // Act
            string actual = await RunAsync(session, sql);

            // Assert
            actual.ShouldBe(expected, $"Indexes: {indexed}");
        }
    }

    private static async Task<SqlDatabaseSession> OpenAsync(SqlDatabaseEngine engine, bool indexed)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string sql in new[]
        {
            "CREATE TABLE t(id INT,k INT)", "INSERT INTO t VALUES(1,1),(2,2),(3,3),(4,4),(5,1),(6,2),(7,3),(8,4)",
            "CREATE TABLE u(k INT,s TEXT)", "INSERT INTO u VALUES(1,'k1'),(2,'k2'),(3,'k3'),(4,'k4')",
            "CREATE TABLE one(k INT,v INT)", "INSERT INTO one VALUES(1,1)",
            "CREATE TABLE none(id INT)", "CREATE TABLE target(id INT,v INT)",
            "CREATE VIEW endless AS WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM r) SELECT n FROM r",
        })
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            result.Status.ShouldBe(DatabaseResultStatus.Success, sql);
        }
        foreach (string column in indexed ? new[] { "t(id)", "t(k)", "u(k)", "one(k)" } : [])
        {
            var result = await session.ExecuteAsync($"CREATE INDEX by_{column[0]}_{column[^2]} ON {column}", cancellationToken: CancellationToken.None);
            result.Status.ShouldBe(DatabaseResultStatus.Success, column);
        }
        return session;
    }

    // The hook stops a recursion that no longer ends, so that such a test fails instead of hanging.
    private static async Task<string> RunAsync(SqlDatabaseSession session, string sql)
    {
        SqlPlanExecutor.RecursiveProgress = (_, candidates, _) => candidates.ShouldBeLessThan(mostCandidates, "The recursion does not end.");
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            result.Status.ShouldBe(DatabaseResultStatus.Success, string.Join(" ", result.Diagnostics.Select(diagnostic => diagnostic.Message)));
            await using var set = result.ShouldBeAssignableTo<DatabaseResultSet>();
            var rows = new List<string>();
            await foreach (var row in set.GetRowsAsync(CancellationToken.None))
            {
                rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i => Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture))));
            }
            return string.Join('|', rows);
        }
        finally { SqlPlanExecutor.RecursiveProgress = null; }
    }
}
