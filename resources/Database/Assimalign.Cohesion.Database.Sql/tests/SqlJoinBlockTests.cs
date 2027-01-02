using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises the boundaries at which joins can discard, extend and test a row.
/// </summary>
public sealed class SqlJoinBlockTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - The plan keeps exactly the possible extensions")]
    [InlineData("(a LEFT JOIN b ON a.k=b.k) WHERE b.k=1", "Inner")]
    [InlineData("a RIGHT JOIN b ON a.k=b.k WHERE a.k=1", "Inner")]
    [InlineData("(a LEFT JOIN b ON a.k=b.k) JOIN c ON c.k=b.k", "Inner,Inner")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE a.k=1", "LeftOuter")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE b.k=1", "LeftOuter")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE a.k=1 AND b.k=1", "Inner")]
    [InlineData("(a FULL JOIN b ON a.k=b.k) LEFT JOIN c ON c.k=b.k " +
        "WHERE c.k=1 AND a.k=1", "Inner,Inner")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON c.k=b.k) ON a.k=b.k WHERE c.k=1", "Inner,Inner")]
    [InlineData("a RIGHT JOIN b ON a.k=b.k WHERE a.k IS NULL", "LeftOuter")]
    [InlineData("a RIGHT JOIN b ON a.k=b.k WHERE COALESCE(a.k,1)=1", "LeftOuter")]
    [InlineData("a RIGHT JOIN b ON a.k=b.k WHERE a.k=1 OR b.k=2", "LeftOuter")]
    [InlineData("a LEFT JOIN b ON a.k=b.k WHERE b.k=1/a.k", "Inner")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE b.k=1/a.k", "LeftOuter")]
    [InlineData("a RIGHT JOIN b ON a.k=b.k WHERE a.k=ANY(ARRAY[b.k,1])", "Inner")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE a.k=ANY(ARRAY[b.k,1])", "LeftOuter")]
    [InlineData("a RIGHT JOIN b ON a.k=b.k WHERE a.k<>ALL(ARRAY[b.k,1])", "LeftOuter")]
    [InlineData("(a LEFT JOIN b ON a.k=b.k) JOIN c ON b.k=1/c.k", "Inner,Inner")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON c.k=b.k) ON a.k=b.k WHERE c.k=1/a.k", "Inner,Inner")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON c.k=b.k) ON a.k=b.k WHERE c.k=1 OR c.k=2", "Inner,Inner")]
    [InlineData("a LEFT JOIN (b LEFT JOIN c ON c.k=b.k) ON a.k=b.k WHERE c.k IN (SELECT k FROM d)", "Inner,Inner")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE COALESCE(a.k,b.k)=1", "FullOuter")]
    [InlineData("a FULL JOIN b USING(k) WHERE k=1", "FullOuter")]
    public async Task Explain_OuterJoin_ShouldShowTheReducedKinds(string from, string kinds)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-reduction", new());
        await using var session = await SeedAsync(engine);

        // Act
        var plan = await Rows(session, $"EXPLAIN SELECT a.k,b.k FROM {from}");

        // Assert
        plan.Where(row => row[2] is "JoinStep" or "JoinBlock")
            .Select(row => ((string)row[5]!).Split(';')[0]).ShouldBe(kinds.Split(','), from);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A row without a partner never reaches a condition that can fail")]
    [InlineData("a LEFT JOIN b ON a.k=b.k WHERE b.k=1/a.k")]
    [InlineData("b RIGHT JOIN a ON a.k=b.k WHERE b.k=1/a.k")]
    [InlineData("a FULL JOIN b ON a.k=b.k WHERE b.k=1/a.k")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.k=c.k) ON a.k=b.k WHERE c.k=1/a.k")]
    [InlineData("(a LEFT JOIN b ON a.k=b.k) JOIN c ON b.k=1/a.k AND c.k=b.k")]
    public async Task ExecuteAsync_RowWithoutPartner_ShouldNotReachTheDivision(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-partner-guard", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "INSERT INTO a VALUES(0)");

        // Act
        var rows = await Rows(session, "SELECT a.k FROM " + from);

        // Assert
        RowsOf(rows).ShouldBe(["1"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A lower ON guards each failing comparison")]
    [InlineData("((SELECT 1 AS k) a JOIN (SELECT 1 AS k) b ON FALSE) JOIN (SELECT 0 AS k) c ON 1/c.k>0")]
    [InlineData("(a LEFT JOIN b ON TRUE) JOIN c ON b.k IS NULL JOIN d ON 1/d.k>0")]
    public async Task ExecuteAsync_LowerOn_ShouldDiscardRowsBeforeDivision(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-on-guard", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "INSERT INTO b SELECT n FROM GENERATE_SERIES(1,1000) AS g(n)");
        await Execute(session, "INSERT INTO d VALUES(0)");

        // Act
        var rows = await Rows(session, "SELECT a.k FROM " + from);

        // Assert
        rows.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A comparison of unlike arrays waits for the block")]
    public async Task ExecuteAsync_EmptyGroup_ShouldSkipTheArrayComparison()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-array-guard", new());
        await using var session = await SeedAsync(engine, empty: true);
        await Execute(session, "CREATE TABLE items(k INT, numbers INT[], words TEXT[])");
        await Execute(session, "INSERT INTO items VALUES(1, ARRAY[1], ARRAY['x'])");

        // Act
        var rows = await Rows(session, "SELECT x.k FROM items x LEFT JOIN " +
            "(items y JOIN a ON a.k=y.k) ON x.numbers<>y.words");

        // Assert
        RowsOf(rows).ShouldBe(["1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A block ON can require a nested partner")]
    public async Task Explain_BlockOn_ShouldReduceOnlyItsAddedSide()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-block-on", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT a.k,b.k,c.k FROM a " +
            "LEFT JOIN (b LEFT JOIN c ON c.k=b.k) ON a.k=c.k ORDER BY a.k";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var rows = await Rows(session, sql);

        // Assert
        var block = plan.Single(row => Equals(row[2], "JoinBlock"));
        string detail = (string)block[5]!;
        detail.ShouldContain("LeftOuter", Case.Sensitive);
        detail.ShouldContain("a.k");
        detail.ShouldContain("c.k");
        var steps = plan.Where(row => Equals(row[1], block[0])).ToArray();
        steps.Length.ShouldBe(2);
        steps.Where(step => Equals(step[2], "JoinStep"))
            .ShouldContain(step => ((string)step[5]!).StartsWith("Inner;",
                StringComparison.Ordinal));
        RowsOf(rows).ShouldBe(["1,1,1", "2,2,2", "3,,", "4,,"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A FULL key restricts both equal indexes")]
    [InlineData("USING(k) WHERE k=1", "1,1", 2)]
    [InlineData("ON a.k=b.k WHERE COALESCE(a.k,b.k)=1", "1,1", 2)]
    [InlineData("USING(k) WHERE k=4", "4,", 1)]
    [InlineData("USING(k) WHERE k=5", ",5", 1)]
    public async Task ExecuteAsync_FullKey_ShouldReadBothRanges(
        string condition, string expected, long reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-full-key", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "INSERT INTO b VALUES(5)");
        await Execute(session, "INSERT INTO a SELECT n FROM GENERATE_SERIES(10,1000) g(n)");
        await Execute(session, "INSERT INTO b SELECT n FROM GENERATE_SERIES(10,1000) g(n)");
        await Execute(session, "CREATE INDEX ak ON a(k)");
        await Execute(session, "CREATE INDEX bk ON b(k)");

        // Act
        var rows = await Rows(session, "SELECT a.k,b.k FROM a FULL JOIN b " + condition);

        // Assert
        RowsOf(rows).ShouldBe([expected]);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A FULL key keeps its written spelling")]
    [InlineData("k COLLATE binary = 'Ada'")]
    [InlineData("b.k IS NOT NULL")]
    public async Task ExecuteAsync_FullUsing_ShouldKeepTheMatchedSpelling(string where)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-collation", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(k TEXT COLLATE case_insensitive)");
        await Execute(session, "CREATE TABLE b(k TEXT COLLATE case_insensitive)");
        await Execute(session, "INSERT INTO a VALUES ('Ada')");
        await Execute(session, "INSERT INTO b VALUES ('ADA')");

        // Act
        var rows = await Rows(session,
            "SELECT k,a.k,b.k FROM a FULL JOIN b USING(k) WHERE " + where);

        // Assert
        rows.Single().ShouldBe(new object?[] { "Ada", "Ada", "ADA" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Two blocks ending together extend independently")]
    [InlineData("AND c.k IS NULL", "", "1,,,|2,2,,|3,3,,|4,,,")]
    [InlineData("", "WHERE c.k IS NULL", "2,2,,|3,3,,|4,,,")]
    [InlineData("", "", "1,1,1,1|2,2,,|3,3,,|4,,,")]
    public async Task ExecuteAsync_SharedBlockEnd_ShouldTestTheExtendedRow(
        string on, string where, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-nested-block", new());
        await using var session = await SeedAsync(engine);
        string sql = "SELECT a.k,b.k,c.k,d.k FROM a LEFT JOIN " +
            "(b LEFT JOIN (c JOIN d ON d.k=c.k) ON b.k=c.k) " +
            $"ON a.k=b.k {on} {where} ORDER BY a.k";

        // Act
        var rows = await Rows(session, sql);

        // Assert
        RowsOf(rows).ShouldBe(expected.Split('|'));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A rejected outer row never opens its block")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_OuterOnlyOn_ShouldSkipTheWholeBlock(bool empty)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-block-guard", new());
        await using var session = await SeedAsync(engine, empty);
        const string sql = "SELECT a.k,b.k,c.k FROM a " +
            "LEFT JOIN (b JOIN c ON c.k=b.k) ON a.k<0 ORDER BY a.k";

        // Act
        var rows = await Rows(session, sql);

        // Assert
        if (empty) { rows.ShouldBeEmpty(); }
        else { RowsOf(rows).ShouldBe(["1,,", "2,,", "3,,", "4,,"]); }
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(empty ? 0 : 4);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An optional FULL input opens on demand")]
    [InlineData(true, 0)]
    [InlineData(false, 9)]
    public async Task ExecuteAsync_FullOperand_ShouldReadItsInputsOnce(bool empty, long reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-full-operand", new());
        await using var session = await SeedAsync(engine, empty);

        // Act
        var rows = await Rows(session, "SELECT a.k,b.k,c.k FROM a LEFT JOIN " +
            "(b FULL JOIN c ON b.k=c.k) ON a.k=COALESCE(b.k,c.k) ORDER BY a.k");

        // Assert
        if (empty) { rows.ShouldBeEmpty(); }
        else { RowsOf(rows).ShouldBe(["1,1,1", "2,2,2", "3,3,", "4,,"]); }
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A recursive anchor extends its whole group")]
    public async Task ExecuteAsync_RecursiveAnchor_ShouldKeepTheWrittenBlock()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-recursive-anchor", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await Rows(session, "WITH RECURSIVE r(k) AS " +
            "(SELECT b.k FROM a LEFT JOIN (b JOIN c ON FALSE) ON a.k=b.k " +
            "UNION ALL SELECT CAST(k+1 AS INT) FROM r WHERE k<2) SELECT COUNT(*), COUNT(k) FROM r");

        // Assert
        RowsOf(rows).ShouldBe(["4,0"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An outer guard skips the correlated FULL build")]
    public async Task ExecuteAsync_CorrelatedOperand_ShouldSkipRejectedRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-correlated-guard", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await Rows(session, "SELECT b.k, (SELECT COUNT(*) FROM a LEFT JOIN " +
            "(c FULL JOIN (a e JOIN b f ON 1/(e.k-b.k)=f.k) ON c.k=e.k) " +
            "ON FALSE WHERE a.k=b.k) FROM b ORDER BY b.k");

        // Assert
        RowsOf(rows).ShouldBe(["1,1", "2,1", "3,1"]);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A correlated FULL operand uses each enclosing row")]
    public async Task ExecuteAsync_FullOperand_ShouldUseTheCurrentKey()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-outer-key", new());
        await using var session = await SeedAsync(engine, empty: true);

        // Act
        var rows = await Rows(session, "SELECT b.k, (SELECT COUNT(*) FROM a FULL JOIN " +
            "(c JOIN d ON c.k=d.k AND c.k=b.k) ON a.k=c.k) FROM b ORDER BY b.k");

        // Assert
        RowsOf(rows).ShouldBe(["1,1", "2,0", "3,0"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - FULL can stop a composite probe at its page")]
    public async Task ExecuteAsync_FullOperand_ShouldStopAfterTheFirstProbe()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-full-page", new());
        await using var session = await SeedAsync(engine, empty: true);

        // Act
        var rows = await Rows(session, "SELECT b.k,c.k FROM (b CROSS JOIN c) " +
            "FULL JOIN a ON a.k=b.k LIMIT 1");

        // Assert
        rows.Length.ShouldBe(1);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A page never hides rows of a composite probe")]
    [InlineData("SELECT COUNT(x),COUNT(*) FROM (SELECT a.k FROM {0} LIMIT 2 OFFSET 2) AS p(x)", "2,2")]
    [InlineData("SELECT COUNT(x),COUNT(*) FROM (SELECT DISTINCT a.k FROM {0} LIMIT 2) AS p(x)", "2,2")]
    [InlineData("SELECT a.k,b.k FROM {0} WHERE a.k IS NULL OR a.k=4 LIMIT 1", "4,")]
    [InlineData("SELECT a.k,b.k FROM {0} ORDER BY a.k DESC LIMIT 1", "4,")]
    [InlineData("SELECT COUNT(*) FROM {0} LIMIT 1", "8")]
    [InlineData("SELECT MIN(n) FROM (SELECT COUNT(*) FROM {0} GROUP BY a.k LIMIT 1) AS p(n)", "2")]
    [InlineData("SELECT MIN(n) FROM (SELECT COUNT(*) OVER () FROM {0} LIMIT 1) AS p(n)", "8")]
    public async Task ExecuteAsync_FullOperandWithPage_ShouldProbeEveryRowThatCounts(
        string sql, string expected)
    {
        // Arrange. Every row of b has partners, so no row of the answer lacks a.k.
        await using var engine = SqlDatabaseEngine.Create("join-full-pages", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await Rows(session,
            sql.Replace("{0}", "(a CROSS JOIN c) FULL JOIN b ON b.k=a.k"));

        // Assert
        RowsOf(rows).ShouldBe([expected]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - UNKNOWN after a block guards a later ON")]
    public async Task ExecuteAsync_ExtendedRow_ShouldStopAtUnknown()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-unknown", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await Rows(session, "SELECT a.k FROM a JOIN (b JOIN (c LEFT JOIN d ON FALSE) " +
            "ON d.k=0 OR c.k<0) ON 1/(a.k-1)>0");

        // Assert
        rows.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A lower ON guards division in the upper ON")]
    [InlineData("a LEFT JOIN (b JOIN c ON b.k=c.k) ON 1/b.k=1")]
    [InlineData("(b JOIN c ON b.k=c.k) RIGHT JOIN a ON 1/b.k=1")]
    public async Task ExecuteAsync_FallibleOn_ShouldWaitForTheLowerJoin(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-guard", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "INSERT INTO b VALUES(0)");
        string sql = $"SELECT a.k,b.k FROM {from} ORDER BY a.k";

        // Act
        var rows = await Rows(session, sql);
        await Execute(session, "INSERT INTO c VALUES(0)");
        var failure = await Should.ThrowAsync<DatabaseException>(() => Rows(session, sql));

        // Assert
        RowsOf(rows).ShouldBe(["1,1", "2,1", "3,1", "4,1"]);
        failure.Diagnostics.Single().Code.ShouldBe("CS02001");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A calculation above a group leaves the group its key")]
    [InlineData("x JOIN (y JOIN z ON z.y = y.k) ON 10 / z.q > 3 AND y.x = x.k")]
    [InlineData("(y JOIN z ON z.y = y.k) JOIN x ON 10 / z.q > 3 AND y.x = x.k")]
    public async Task ExecuteAsync_FallibleOnAboveGroup_ShouldUseTheKeyOfTheGroup(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-group-key", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE x(k INT PRIMARY KEY)");
        await Execute(session, "CREATE TABLE y(k INT PRIMARY KEY, x INT)");
        await Execute(session, "CREATE TABLE z(y INT, q INT)");
        await Execute(session, "INSERT INTO x SELECT n FROM GENERATE_SERIES(1, 200) g(n)");
        await Execute(session, "INSERT INTO y SELECT n, 201 - n FROM GENERATE_SERIES(1, 200) g(n)");
        await Execute(session, "INSERT INTO z SELECT 1 + MOD(n, 200), 1 + MOD(n, 5) FROM GENERATE_SERIES(1, 400) g(n)");
        // The group drops both rows, one with UNKNOWN and one with FALSE. So nothing divides by their zero.
        await Execute(session, "INSERT INTO z VALUES(NULL, 0), (900, 0)");

        // Act
        var flat = await Rows(session, "SELECT COUNT(*), SUM(z.q) FROM x JOIN y ON y.x = x.k JOIN z ON z.y = y.k AND 10 / z.q > 3");
        long pairs = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;
        var rows = await Rows(session, $"SELECT COUNT(*), SUM(z.q) FROM {from}");

        // Assert
        RowsOf(flat).ShouldBe(["160,240"]);
        RowsOf(rows).ShouldBe(["160,240"]);
        pairs.ShouldBeLessThan(1_000);
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBe(pairs);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An equality inside an added pair is no way in for the outer row")]
    [InlineData("x LEFT JOIN (y CROSS JOIN z) ON z.y = y.k AND z.q = x.k")]
    [InlineData("(y CROSS JOIN z) RIGHT JOIN x ON z.q = x.k AND z.y = y.k")]
    public async Task ExecuteAsync_AddedPairWithItsOwnKey_ShouldStartAtTheInputOfTheOuterKey(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-pair-key", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE x(k INT PRIMARY KEY)");
        await Execute(session, "CREATE TABLE y(k INT PRIMARY KEY)");
        await Execute(session, "CREATE TABLE z(y INT, q INT)");
        await Execute(session, "INSERT INTO x SELECT n FROM GENERATE_SERIES(1, 200) g(n)");
        await Execute(session, "INSERT INTO y SELECT n FROM GENERATE_SERIES(1, 200) g(n)");
        await Execute(session, "INSERT INTO z SELECT 1 + MOD(n, 200), 1 + MOD(n, 5) FROM GENERATE_SERIES(1, 400) g(n)");

        // Act
        var inner = await Rows(session, "SELECT COUNT(*), SUM(z.q) FROM x LEFT JOIN (y JOIN z ON z.y = y.k) ON z.q = x.k");
        long pairs = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;
        var rows = await Rows(session, $"SELECT COUNT(*), SUM(z.q) FROM {from}");

        // Assert
        RowsOf(inner).ShouldBe(["595,1200"]);
        RowsOf(rows).ShouldBe(["595,1200"]);
        pairs.ShouldBeLessThan(1_000);
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBe(pairs);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Calls inside a group see each match once")]
    [InlineData("observe(b.k)")]
    [InlineData("nextval('s')")]
    public async Task ExecuteAsync_ObservableGroup_ShouldRunOnce(string call)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("join-group-calls");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int _) => ++calls,
            SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE SEQUENCE s");
        await Execute(session, "INSERT INTO a VALUES(1),(1)");
        string sql = "SELECT COUNT(*) FROM a LEFT JOIN " +
            $"(b JOIN c ON b.k=c.k AND {call}>0) ON a.k=b.k";

        // Act
        var rows = await Rows(session, sql);
        if (call == "nextval('s')")
        {
            calls = Convert.ToInt32((await Rows(session, "SELECT currval('s')")).Single().Single());
        }

        // Assert
        rows.Single().Single().ShouldBe(6L);
        calls.ShouldBe(2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A block reuses its hash for every outer row")]
    [InlineData(262144, true)]
    [InlineData(1048576, false)]
    public async Task ExecuteAsync_ReopenedBlock_ShouldBuildExactlyOnce(int budget, bool spilled)
    {
        // Arrange
        string folder = Directory.CreateTempSubdirectory("join-block-hash-").FullName;
        try
        {
            await using var engine = SqlDatabaseEngine.Create("join-hash", new()
            {
                StatementMemoryBudget = budget,
                StatementTempSpaceQuota = 8 * 1024 * 1024,
                TempDirectory = folder,
            });
            await using var session = await SeedAsync(engine);
            await Execute(session, "INSERT INTO a SELECT MOD(n,4)+1 " +
                "FROM GENERATE_SERIES(1,60) g(n)");
            await Execute(session, "CREATE TABLE wide(k INT, body VARCHAR(600))");
            await Execute(session, "INSERT INTO wide SELECT n,RPAD('x',500,'x') " +
                "FROM GENERATE_SERIES(1,500) g(n)");
            const string sql = "SELECT COUNT(*),COUNT(b.k),SUM(CHAR_LENGTH(wide.body)) " +
                "FROM a LEFT JOIN (b JOIN wide ON wide.k=b.k) ON a.k=b.k";

            // Act
            var rows = await Rows(session, sql);
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();

            // Assert
            RowsOf(rows).ShouldBe(["64,48,24000"]);
            metrics.RecordsExamined.ShouldBe(64 + 3 + 500);
            metrics.JoinAccessPaths.ShouldContain("join-hash");
            (SqlHashSpillMetrics.For(metrics)?.PhysicalBytes > 0).ShouldBe(spilled);
            metrics.HashMemoryBytes.ShouldBe(0);
            metrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A loop can take over a refused hash build")]
    [InlineData("a LEFT JOIN b ON b.k=a.k")]
    [InlineData("b RIGHT JOIN a ON b.k=a.k")]
    [InlineData("(a FULL JOIN c ON a.k=c.k) CROSS JOIN b WHERE COALESCE(a.k,c.k)=b.k")]
    public async Task ExecuteAsync_HashTooLarge_ShouldCompareEveryPair(string from)
    {
        // Arrange. At row 257 the hash doubles its arrays. A list fits in this grant.
        await using var engine = SqlDatabaseEngine.Create("join-fallback", new()
        {
            StatementMemoryBudget = 31000,
        });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string name in new[] { "a", "b", "c" })
        {
            await Execute(session, $"CREATE TABLE {name}(k INT)");
            int count = name == "b" ? 257 : 9;
            await Execute(session,
                $"INSERT INTO {name} SELECT n FROM GENERATE_SERIES(1,{count}) g(n)");
        }
        string sql = "SELECT COUNT(*),SUM(b.k) FROM " + from;

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var rows = await Rows(session, sql);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();

        // Assert
        plan.ShouldContain(row => Equals(row[2], "JoinStep") && Equals(row[3], "dbo.b") &&
            ((string)row[5]!).Contains("; HashJoin", StringComparison.Ordinal));
        RowsOf(rows).ShouldBe(["9,45"]);
        metrics.JoinCandidatePairs.ShouldBeGreaterThanOrEqualTo(9 * 257);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A thousand inputs and groups fit the join stack")]
    [InlineData("chain")]
    [InlineData("right")]
    [InlineData("groups")]
    [InlineData("blocks")]
    public async Task ExecuteAsync_DeepJoin_ShouldReachTheLastTable(string shape)
    {
        // Arrange. The parser separately limits expression and parenthesis depth.
        await using var engine = SqlDatabaseEngine.Create("join-depth", new()
        {
            ExpressionNestingLimit = 1024,
        });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(k INT)");
        await Execute(session, "INSERT INTO t VALUES(1)");
        string from = shape switch
        {
            "groups" => new string('(', 1000) + "t t0 RIGHT JOIN t t1000 ON t0.k=t1000.k" +
                new string(')', 1000),
            "blocks" => string.Concat(Enumerable.Range(0, 1000).Select(i =>
                $"t t{i} LEFT JOIN (")) + "t t1000" +
                string.Concat(Enumerable.Range(0, 1000).Reverse().Select(i =>
                    $") ON t{i}.k=t{i + 1}.k")),
            _ => "t t0" + string.Concat(Enumerable.Range(1, 1000).Select(i =>
                $" {(shape == "right" && i == 1000 ? "RIGHT" : "LEFT")} JOIN t t{i} " +
                $"ON t{i - 1}.k=t{i}.k")),
        };

        // Act
        var rows = await Rows(session, $"SELECT t0.k,t1000.k FROM {from}");

        // Assert
        rows.Single().ShouldBe(new object?[] { 1, 1 });
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine, bool empty = false)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string name in new[] { "a", "b", "c", "d" })
        {
            await Execute(session, $"CREATE TABLE {name}(k INT)");
            if (empty && name == "a") { continue; }
            int count = 4 - (name[0] - 'a');
            await Execute(session,
                $"INSERT INTO {name} SELECT n FROM GENERATE_SERIES(1,{count}) g(n)");
        }
        return session;
    }

    private static string[] RowsOf(object?[][] rows)
        => rows.Select(row => string.Join(',', row)).ToArray();
}
