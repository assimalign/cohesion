using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlJoinKeySetTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - An impossible required row ends a flat join")]
    [InlineData("p JOIN q ON q.x=p.x WHERE 1=0")]
    [InlineData("p JOIN q ON q.x=p.x AND 1=0")]
    [InlineData("p JOIN q ON q.x=p.x AND q.id=NULL")]
    [InlineData("p CROSS JOIN q WHERE p.id=2 AND p.id=3")]
    [InlineData("p LEFT JOIN q ON q.x=p.x WHERE q.id>5 AND q.id<3")]
    [InlineData("p LEFT JOIN q ON q.x=p.x AND q.id=2 WHERE q.id=3")]
    [InlineData("p LEFT JOIN q ON q.x=p.x AND q.id>5 AND q.id<3 WHERE q.x=3")]
    [InlineData("p LEFT JOIN q ON q.x=p.x AND q.id>5 JOIN p r ON r.x=p.x AND q.id<3")]
    [InlineData("p JOIN q ON q.x=p.x JOIN p r ON r.x=p.x AND q.id>5 WHERE q.id<3")]
    [InlineData("p JOIN q ON q.x=p.x LEFT JOIN p r ON r.x=p.x JOIN q s ON s.x=p.x AND s.id>5 AND s.id<3")]
    [InlineData("p JOIN q ON q.x=p.x JOIN p r ON r.x=q.x JOIN q s ON s.x=r.x WHERE p.id=NULL")]
    [InlineData("p LEFT JOIN q ON q.x=p.x WHERE q.id=(SELECT MAX(id) FROM p WHERE id<0)")]
    [InlineData("p LEFT JOIN q ON q.x=p.x WHERE q.id IN (SELECT id FROM p WHERE id<0)")]
    [InlineData("p JOIN q ON q.x=p.x AND q.id=(SELECT MAX(id) FROM p WHERE id<0)")]
    [InlineData("p LEFT JOIN q ON q.x=p.x WHERE q.x=(SELECT MAX(id) FROM p WHERE id<0)")]
    [InlineData("p JOIN q ON q.x=p.x AND q.x IN (SELECT id FROM p WHERE id<0)")]
    [InlineData("p LEFT JOIN q ON q.x=p.x AND q.id=2 WHERE (q.id=3) IS TRUE")]
    [InlineData("p LEFT JOIN q ON q.x=p.x AND q.id=2 WHERE (q.id=2) IS FALSE")]
    public async Task ExecuteAsync_ImpossibleCondition_ShouldReadNoInputs(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("empty", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Pair(session);

        // Act
        var rows = await Rows(session, "SELECT COUNT(*) FROM " + from);

        // Assert
        rows.Single()[0].ShouldBe(0L);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A LEFT step distinguishes an impossible partner from an unmatched row")]
    [InlineData("AND q.id>5 AND q.id<3", "1,2,3,4", 4)]
    [InlineData("AND p.id>5 AND p.id<3", "1,2,3,4", 4)]
    [InlineData("AND 1=0", "1,2,3,4", 4)]
    [InlineData("AND q.id IN (SELECT id FROM p WHERE id<0)", "1,2,3,4", 4)]
    [InlineData("WHERE q.id IS NULL", "2,4", 6)]
    [InlineData("WHERE (q.id>5) IS UNKNOWN", "2,4", 6)]
    [InlineData("AND p.id BETWEEN 5 AND 2", "1,2,3,4", 4)]
    public async Task ExecuteAsync_LeftStep_ShouldPreserveUnmatchedRows(string term, string expected, long reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("left", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Pair(session);

        // Act
        var rows = await Rows(session, $"SELECT p.id FROM p LEFT JOIN q ON q.id=p.id {term} ORDER BY p.id");

        // Assert
        string.Join(",", rows.Select(r => r[0])).ShouldBe(expected);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
    }

    private static async Task Pair(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE p(id INT PRIMARY KEY,x INT)");
        await Execute(session, "CREATE TABLE q(id INT PRIMARY KEY,x INT)");
        await Execute(session, "INSERT INTO p VALUES(1,1),(2,2),(3,3),(4,4)");
        await Execute(session, "INSERT INTO q VALUES(1,1),(3,3)");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Impossible associations have no targets and unmatched MERGE rows insert")]
    public async Task ExecuteAsync_ImpossibleAssociation_ShouldPreserveMergeSource()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("targets", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Pair(session);

        // Act and assert
        (await Rows(session, "UPDATE p SET x=5 FROM q WHERE p.x=q.x AND q.id=1 AND q.id=2 RETURNING p.id")).ShouldBeEmpty();
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        (await Rows(session, "DELETE FROM p USING q WHERE p.x=q.x AND q.id IN (SELECT id FROM p WHERE id<0) RETURNING p.id")).ShouldBeEmpty();
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
        await Execute(session, "MERGE INTO p USING q ON 1=0 WHEN NOT MATCHED THEN INSERT (id,x) VALUES (q.id+10,q.x)");
        (await Rows(session, "SELECT id FROM p ORDER BY id")).Select(row => row[0]).ShouldBe([1, 2, 3, 4, 11, 13]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Counted rows supply an ON join once")]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(16)]
    [InlineData(17)]
    public async Task ExecuteAsync_CountedSide_ShouldReadOnce(int count)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("counted", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);

        // Act
        var rows = await Rows(session, $"SELECT COUNT(*) FROM a JOIN b ON b.x=a.x WHERE b.id<={count}");

        // Assert
        rows.Single()[0].ShouldBe((long)count);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(count == 0 ? 0 : 1000 + count);
        if (count > 0) { session.LastStatementMetrics.JoinAccessPaths.ShouldBe(["join-hash"]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A discarded seek supplies no row count to an ON join")]
    public async Task ExecuteAsync_BroadBoolean_ShouldPriceTheChosenScan()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("scan", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);

        // Act
        var rows = await Rows(session, "SELECT COUNT(*) FROM a LEFT JOIN b ON b.x=a.x WHERE NOT a.f");

        // Assert
        rows.Single()[0].ShouldBe(990L);
        session.LastStatementMetrics!.JoinAccessPaths.ShouldBe(["join-hash"]);
        session.LastStatementMetrics.RecordsExamined.ShouldBe(2000);
    }

    private static async Task LargePair(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY,x INT,f BOOLEAN NOT NULL)");
        await Execute(session, "CREATE TABLE b(id INT PRIMARY KEY,x INT)");
        await Execute(session, "INSERT INTO a SELECT n,n,n>990 FROM GENERATE_SERIES(1,1000) g(n)");
        await Execute(session, "INSERT INTO b SELECT n,n FROM GENERATE_SERIES(1,1000) g(n)");
        await Execute(session, "CREATE INDEX af ON a(f)");
        await Execute(session, "CREATE INDEX bx ON b(x)");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A list or an empty range can rule out a required partner")]
    [InlineData("b.id IN (1,2,3) AND b.x>5000")]
    [InlineData("b.id IN (SELECT id FROM a WHERE id<=3) AND b.x>5000")]
    [InlineData("b.x IN (1002,1004,1006)")]
    [InlineData("b.x IN (SELECT id+1000 FROM a WHERE id<=3)")]
    public async Task ExecuteAsync_RequiredList_ShouldAvoidThePreservedTable(string term)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("required-list", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);

        // Act
        var rows = await Rows(session, $"SELECT COUNT(*) FROM a LEFT JOIN b ON b.x=a.id WHERE {term}");

        // Assert
        rows.Single()[0].ShouldBe(0L);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(term.Contains("SELECT", StringComparison.Ordinal) ? 3 : 0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Many absent keys cost more than a small table")]
    public async Task ExecuteAsync_LongList_ShouldScanSmallTable()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("list", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);
        await Execute(session, "CREATE TABLE c(id INT PRIMARY KEY,x INT)");
        await Execute(session, "INSERT INTO c SELECT n,n FROM GENERATE_SERIES(1,100) g(n)");
        await Execute(session, "CREATE INDEX cx ON c(x)");

        // Act and assert
        foreach (string list in new[] { "SELECT id+1000 FROM a", string.Join(",", Enumerable.Range(1001, 1000)) })
        {
            var rows = await Rows(session, $"SELECT COUNT(*) FROM c WHERE x IN ({list})");
            rows.Single()[0].ShouldBe(0L);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(list.StartsWith("SELECT", StringComparison.Ordinal) ? 1100 : 100);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Correlated reads keep the chosen constant ranges")]
    [InlineData("b.id>900", 100, 200)]
    [InlineData("b.id NOT BETWEEN 51 AND 950", 100, 200)]
    [InlineData("b.id<>1", 999, 2000)]
    [InlineData("NOT (b.id=1)", 999, 2000)]
    [InlineData("b.id IN (1,2,3,4)", 4, 8)]
    [InlineData("b.id IN (SELECT id FROM a WHERE id<=4)", 4, 12)]
    public async Task ExecuteAsync_RepeatedCount_ShouldReadTheConstantPathTwice(string filter, int expected, long reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("kept", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CorrelatedPair(session);
        string query = $"SELECT (SELECT COUNT(*) FROM b WHERE b.x=a.id AND {filter}) FROM a";

        // Act
        var rows = await Rows(session, query);

        // Assert
        rows.Length.ShouldBe(10);
        rows.Sum(row => (long)row[0]!).ShouldBe(expected);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(10 + reads);
        if (reads == 200)
        {
            var plan = await Rows(session, "EXPLAIN " + query);
            plan.ShouldContain(row => Equals(row[2], "KeyedIndexSeek") &&
                row[5]!.ToString()!.Contains("keeps_rows=from_second_run"));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Kept rows serve EXISTS, UPDATE and a joined subquery")]
    [InlineData("SELECT id FROM a WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.x=a.id AND b.id>995)", 5, 20)]
    [InlineData("UPDATE a SET x=1 WHERE NOT EXISTS (SELECT 1 FROM b WHERE b.x=a.id AND b.id>995) RETURNING id", 5, 20)]
    [InlineData("SELECT (SELECT COUNT(*) FROM b JOIN a p ON p.id=b.x WHERE b.x=a.id AND b.id>900) FROM a", 10, 310)]
    public async Task ExecuteAsync_RepeatedInput_ShouldShareTheRead(string sql, int count, int most)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("reused", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CorrelatedPair(session);

        // Act
        var rows = await Rows(session, sql);

        // Assert
        rows.Length.ShouldBe(count);
        if (count == 10) { rows.ShouldAllBe(row => Equals(row[0], 10L)); }
        else { rows.Select(row => (int)row[0]!).Order().ShouldBe([1, 2, 3, 4, 5]); }
        session.LastStatementMetrics!.RecordsExamined.ShouldBeLessThanOrEqualTo(most);
    }

    private static async Task CorrelatedPair(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY,x INT)");
        await Execute(session, "CREATE TABLE b(id INT PRIMARY KEY,x INT)");
        await Execute(session, "INSERT INTO a SELECT n,0 FROM GENERATE_SERIES(1,10) g(n)");
        await Execute(session, "INSERT INTO b SELECT n,1+(n-1)%10 FROM GENERATE_SERIES(1,1000) g(n)");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A run that loses its kept rows goes on when their index was dropped")]
    public async Task ExecuteAsync_IndexDroppedDuringRun_ShouldReadEachRowOnce()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("dropped", new() { StatementMemoryBudget = 65536 });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY)");
        await Execute(session, "CREATE TABLE b(id INT PRIMARY KEY,x INT,v INT)");
        await Execute(session, "INSERT INTO a VALUES(1),(2),(3),(4)");
        // The index gives the rows in the opposite order of the table.
        await Execute(session, "INSERT INTO b SELECT n,1+(n-1)%4,1000-n FROM GENERATE_SERIES(1,1000) g(n)");
        await Execute(session, "CREATE INDEX bv ON b(v)");
        string query = "SELECT a.id,(SELECT STRING_AGG(CAST(b.id AS TEXT),',') FROM b WHERE b.x=a.id AND b.v>600) FROM a";
        var plan = await Rows(session, "EXPLAIN " + query);
        bool dropped = false;
        SqlStatementMetrics.AfterMemoryReservation = (metrics, _) =>
        {
            // The first text of the second run. Its kept rows stop to fit before its last row.
            if (dropped || metrics.Spill?.Kept is not { Bytes: > 0 }) { return; }
            dropped = true;
            other.ExecuteAsync("DROP INDEX bv ON b").AsTask().GetAwaiter().GetResult();
        };

        // Act
        object?[][] rows;
        try { rows = await Rows(session, query); }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        plan.ShouldContain(row => Equals(row[2], "KeyedIndexSeek") && Equals(row[4], "bv"));
        dropped.ShouldBeTrue();
        rows.Length.ShouldBe(4);
        foreach (var row in rows)
        {
            ((string)row[1]!).Split(',').Select(int.Parse).Order()
                .ShouldBe(Enumerable.Range(1, 399).Where(n => 1 + (n - 1) % 4 == (int)row[0]!));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A short input needs no second choice after a subquery")]
    [InlineData("b.id", "b.id=2", 2, 2)]
    [InlineData("b.id", "b.id<=3", 2, 4)]
    [InlineData("COUNT(*)", "b.id IN (1,2,3)", 1L, 4)]
    public async Task ExplainAsync_KnownKey_ShouldKeepItsFirstChoice(string projection, string condition, object value, long reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("choice", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);

        string sql = $"SELECT {projection} FROM b WHERE {condition} AND b.x IN (SELECT a.x FROM a WHERE a.id=2)";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var rows = await Rows(session, sql);

        // Assert
        plan.ShouldNotContain(row => row[5] != null && row[5]!.ToString()!.Contains("when_lists_are_read"));
        rows.Single()[0].ShouldBe(value);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A list on an ON join keeps its index probes")]
    public async Task ExecuteAsync_ListOnDriver_ShouldProbeTheOtherTable()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("probes", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);
        const string sql = "SELECT COUNT(*) FROM a JOIN b ON b.x=a.x WHERE a.id<=150 OR a.id BETWEEN 200 AND 300";

        // Act
        var rows = await Rows(session, sql);

        // Assert
        rows.Single()[0].ShouldBe(251L);
        session.LastStatementMetrics!.JoinAccessPaths.ShouldBe(["join-seek:bx"]);
        session.LastStatementMetrics.RecordsExamined.ShouldBe(502);
        var plan = await Rows(session, "EXPLAIN " + sql);
        plan.ShouldContain(row => row[5] != null && row[5]!.ToString()!.Contains("join_search=exact_dp"));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A sparse exclusion on a descending key leaves a wide scan")]
    public async Task ExecuteAsync_UnevenGaps_ShouldScanTheMajority()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("gaps", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT PRIMARY KEY,i INT,x INT)");
        for (int first = 1; first <= 3000; first += 500)
        {
            await Execute(session, $"""
                INSERT INTO t SELECT n,CASE WHEN n%11=0 THEN NULL ELSE n*7%60 END,n
                FROM GENERATE_SERIES({first},{first+499}) g(n)
                """);
        }
        await Execute(session, "CREATE INDEX ti ON t(i DESC,id)");

        // Act
        var rows = await Rows(session, """
            SELECT x FROM t WHERE i NOT IN (3,5,7,9,10,17,39,40,41,53,54,55,59,
                67,81,291,529,695,1271,1621,3475,3642,4684)
            """);

        // Assert
        rows.Length.ShouldBe(2137);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(3000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A later list can reach the restricted side of a many-to-many pair")]
    public async Task ExecuteAsync_LaterKeys_ShouldEndBeforeTheFirstPair()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("later", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);
        await Execute(session, "CREATE INDEX ax ON a(x)");

        // Act
        var rows = await Rows(session, """
            SELECT COUNT(*) FROM a p JOIN b q ON q.x=p.x JOIN a u ON u.x=q.x
            JOIN b v ON v.id=u.x WHERE q.x BETWEEN 1 AND 200 AND v.id IN (2000,3000)
            """);

        // Assert
        rows.Single()[0].ShouldBe(0L);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A counted empty range is checked before a retained join prefix")]
    public async Task ExecuteAsync_EmptyRange_ShouldSkipEarlierInputs()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("prefix", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);

        // Act
        var rows = await Rows(session, """
            SELECT COUNT(*) FROM a p JOIN a q ON q.x=p.x JOIN b u ON u.x=q.x WHERE u.id>5000
            """);

        // Assert
        rows.Single()[0].ShouldBe(0L);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Indexes with the same leading column share a prepared list")]
    public async Task Plan_ListOnSeveralIndexes_ShouldShareSortedValues()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lists", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);
        await Execute(session, "CREATE INDEX bx2 ON b(x,id)");
        await Execute(session, "CREATE INDEX bx3 ON b(x DESC,id)");
        string list = string.Join(",", Enumerable.Range(1, 32).Reverse());
        string query = $"SELECT id FROM b WHERE x IN ({list})";

        // Act
        var sql = SqlQueryRequest.FromSql(query).Statement.SqlExpression;
        var plan = new SqlPlanner(database.Catalog, null).Plan(sql).ShouldBeOfType<SqlSelectPlan>();
        var paths = plan.Access.ShouldBeOfType<SqlIndexSeekPath>().Cost!.Alternatives;

        // Assert
        paths.Count.ShouldBe(3);
        paths[0].Keys.Encoded.ShouldBeSameAs(paths[1].Keys.Encoded);
        paths[0].Keys.Ranges![0].Start.Values.ShouldBeSameAs(paths[2].Keys.Ranges![^1].Start.Values);
        var rows = await Rows(session, query + " ORDER BY x DESC");
        rows.Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(1, 32).Reverse());
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(32);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A competing seek can avoid preparing a long list")]
    [InlineData("x=1")]
    [InlineData("x<2")]
    [InlineData("x IN (1,1101)")]
    public async Task Plan_ShortRange_ShouldDelayTheCompetingList(string condition)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("prepare", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await LargePair(session);
        string list = string.Join(",", Enumerable.Range(1, 100));
        string query = $"SELECT id FROM b WHERE {condition} AND id IN ({list})";

        // Act
        var sql = SqlQueryRequest.FromSql(query).Statement.SqlExpression;
        var plan = new SqlPlanner(database.Catalog, null).Plan(sql).ShouldBeOfType<SqlSelectPlan>();

        // Assert
        plan.Access.ShouldBeOfType<SqlIndexSeekPath>().Cost.ShouldBeOfType<SqlListAccessCost>().Pending.Count.ShouldBe(1);
        (await Rows(session, query)).Single()[0].ShouldBe(1);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A NOT IN estimate samples the excluded points")]
    public async Task ExplainAsync_ExcludedKeys_ShouldCountTheComplement()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("excluded", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CorrelatedPair(session);
        await Execute(session, "CREATE INDEX bx ON b(x)");
        string list = string.Join(",", Enumerable.Range(1, 5).Concat(Enumerable.Range(100, 12)));

        // Act
        var plan = await Rows(session, $"EXPLAIN SELECT id FROM b WHERE x NOT IN ({list})");

        // Assert
        var seek = plan.Single(row => Equals(row[2], "IndexSeek"));
        Convert.ToInt64(seek[6]).ShouldBeInRange(400L, 600L);
    }
}
