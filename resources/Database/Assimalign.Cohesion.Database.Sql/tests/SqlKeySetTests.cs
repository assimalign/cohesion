using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;

using static Assimalign.Cohesion.Database.Sql.Internal.SqlKeySetBuilder;
using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlKeySetTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Key sets read the matching records on each statement path")]
    public async Task ExecuteAsync_SparseKeys_ShouldExamineOnlyCandidates()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keys", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, """
            CREATE TABLE m(id INT PRIMARY KEY,a INT NOT NULL,b INT NOT NULL,t VARCHAR(20) NOT NULL,
                n INT,d TIMESTAMP NOT NULL,f BOOLEAN NOT NULL,x INT NOT NULL)
            """);
        foreach (string key in new[] { "a,b", "t", "n", "d", "f" })
        { await Execute(session, $"CREATE INDEX m_{key[0]} ON m({key})"); }
        await Execute(session, "CREATE TABLE s(id INT PRIMARY KEY,a INT,b INT)");
        await Execute(session, "INSERT INTO s VALUES(77,1,5),(78,2,6),(400001,3,7)");
        for (int i = 0; i < 200000; i += 10000)
        {
            await Execute(session, $"""
                INSERT INTO m SELECT g.n,g.n%1000,g.n/1000,'t'||CAST(g.n AS VARCHAR(10)),
                    CASE WHEN g.n%10000=0 THEN NULL ELSE g.n END,
                    TIMESTAMP '2026-01-01 00:00:00'+CAST(CAST(g.n AS VARCHAR(10))||' minutes' AS INTERVAL),
                    g.n%5000=0,g.n FROM GENERATE_SERIES({i + 1},{i + 10000}) AS g(n)
                """);
        }

        // Act and assert. The statement count includes reads by subqueries and both join inputs.
        const string select = "SELECT id FROM m WHERE ";
        await Check(select + "id=77", 1, [77]);
        foreach (var predicate in new[] { "id IN (77,78)", "id=ANY(ARRAY[77,78])", "id=77 OR id=78" })
        { await Check(select + predicate, 2, [77, 78]); }
        await Check(select + "a IN (5,6) AND b=7", 2, [7005, 7006]);
        await Check(select + "(a=5 AND b=7) OR (a=6 AND b=8)", 2, [7005, 8006]);
        await Check(select + "a>999 OR (a=999 AND b>197) ORDER BY a,b LIMIT 3", 2, [198999, 199999]);
        await Check(select + "id<3 OR id>199998", 4, [1, 2, 199999, 200000]);
        await Check(select + "NOT(id>2)", 2, [1, 2]);
        await Check(select + "id NOT BETWEEN 3 AND 199998", 4, [1, 2, 199999, 200000]);
        await Check(select + "t LIKE 't7777%'", 11, [7777, .. Enumerable.Range(77770, 10)]);
        await Check(select + "n IS NULL", 20, [.. Enumerable.Range(1, 20).Select(i => i * 10000)]);
        await Check(select + "n IS NOT DISTINCT FROM 77", 1, [77]);
        foreach (var predicate in new[] { "f", "f IS TRUE" })
        { await Check(select + predicate, 40, [.. Enumerable.Range(1, 40).Select(i => i * 5000)]); }
        await Check(select + "d>=DATE '2026-05-19'", 1281, [.. Enumerable.Range(198720, 1281)]);
        await Check(select + "id>199990.5", 10, [.. Enumerable.Range(199991, 10)]);
        await Check(select + "id>5", 199995, [.. Enumerable.Range(6, 199995)]);
        await Check(select + "id>5 AND id<>77", 199994, [.. Enumerable.Range(6, 71), .. Enumerable.Range(78, 199923)]);
        await Check(select + "1=0", 0, []);
        await Check(select + "id=NULL", 0, []);
        await Check(select + "id IN (SELECT id FROM s)", 5, [77, 78]);
        await Check(select + "id=(SELECT MIN(id) FROM s)", 4, [77]);
        await Check(select + "id>(SELECT MAX(id)-200002 FROM s)", 4, [200000]);
        await Check("SELECT m.id FROM m JOIN s ON s.a=m.x WHERE m.id IN (1,2)", 5, [1, 2]);
        await Check("SELECT m.id FROM m JOIN s ON s.a=m.a WHERE m.id IN (1,2)", 5, [1, 2]);
        await Check("SELECT m.id FROM m JOIN s ON s.id=m.x WHERE m.id IN (SELECT id FROM s)", 7, [77, 78]);
        await Check("UPDATE m SET x=1 WHERE id IN (77,78) RETURNING id", 2, [77, 78]);
        await Check("UPDATE m SET x=1 WHERE id IN (SELECT id FROM s) RETURNING id", 5, [77, 78]);
        await Check("DELETE FROM m WHERE id IN (177,178) RETURNING id", 2, [177, 178]);
        await Check(select + "id IN (277,278) FOR UPDATE", 2, [277, 278]);

        async Task Check(string sql, long reads, int[] expected)
        {
            var result = await Rows(session, sql);
            result.Select(row => (int)row[0]!).Order().ToArray().ShouldBe(expected, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads, sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Bound expressions project each SQL truth value on directed keys")]
    public async Task Build_TruthMasks_ShouldProduceDisjointOrderedIntervals()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("builder", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(a INT,b INT,f BOOLEAN,v VARCHAR(10))");
        await Execute(session, "CREATE INDEX ab ON t(a NULLS FIRST,b NULLS FIRST)");
        await Execute(session, "CREATE INDEX flag ON t(f NULLS FIRST)");
        await Execute(session, "CREATE INDEX txt ON t(v NULLS FIRST)");
        var table = Bind("TRUE").Table;
        var indexes = database.Catalog.GetPlanningIndexes(table.ObjectId);
        var evaluator = new SqlExpressionEvaluator([], null);
        const string nil = "a IS NULL", known = "a IS NOT NULL", below = "a < 2", above = "a >= 2";
        const string equal = "a = 2", unequal = "a < 2 OR a > 2; ranges=2";
        const string points = "a IN (1, 2); ranges=2";
        const string gaps = "a < 1 OR a > 1 AND a < 2 OR a > 2; ranges=3";

        // Act and assert
        Check("a IN (2,1,1)", points, gaps, nil);
        Check("a NOT IN (1,2)", gaps, points, nil);
        Check("a IN (1,NULL)", "a = 1", "none", "a IS NULL OR a < 1 OR a > 1; ranges=3");
        Check("a = ANY(ARRAY[1,2])", points, gaps, nil);
        Check("a <> ALL(ARRAY[1,2])", gaps, points, nil);
        Check("a < SOME(ARRAY[1,2])", below, above, nil);
        Check("a < ALL(ARRAY[2,3])", below, above, nil);
        Check("a = ANY(CAST(ARRAY[] AS INT[]))", "none", "all", "none");
        Check("a > ALL(CAST(ARRAY[] AS INT[]))", "all", "none", "none");
        Check("a = ANY(CAST(NULL AS INT[]))", "none", "none", "all");
        Check("a=2", equal, unequal, nil);
        Check("a<>2", unequal, equal, nil);
        Check("a<2", below, above, nil);
        Check("2<=a", above, below, nil);
        Check("a>2", "a > 2", "a <= 2", nil);
        Check("2>=a", "a <= 2", "a > 2", nil);
        Check("NOT(a>=2)", below, above, nil);
        Check("a IS NULL", nil, known, "none");
        Check("a IS NOT NULL", known, nil, "none");
        Check("a IS DISTINCT FROM NULL", known, nil, "none");
        Check("a IS NOT DISTINCT FROM NULL", nil, known, "none");
        Check("a BETWEEN SYMMETRIC 3 AND 1", "a >= 1 AND a <= 3", "a < 1 OR a > 3; ranges=2", nil);
        Check("a NOT BETWEEN 1 AND 3", "a < 1 OR a > 3; ranges=2", "a >= 1 AND a <= 3", nil);
        Check("f", "f = True", "f = False", "f IS NULL", "flag");
        Check("f IS UNKNOWN", "f IS NULL", "f IN (False, True); ranges=2", "none", "flag");
        Check("v LIKE 'ab%'", "v LIKE 'ab%'", "v < 'ab' OR v >= 'ab' AND v NOT LIKE 'ab%'; ranges=2", "v IS NULL", "txt");
        Check("a=NULL", "none", "none", "all");
        Check("1=0", "none", "all", "none");
        Check("a = 2.5", "none", known, nil);
        Check("a > 3000000000", "none", known, nil);
        foreach (string sql in new[] { "a IN (5,6) AND b=7", "(a=5 AND b=7) OR (a=6 AND b=7)" })
        { Describe(sql).ShouldBe("(a, b) IN ((5, 7), (6, 7)); ranges=2"); }
        Describe("a>999 OR (a=999 AND b>197)").ShouldBe("(a, b) > (999, 197)");
        Describe("a IN (1,2) AND b IN (3,4)", budget: 6400).ShouldBe(points);
        Describe("a IN (1,2)", budget: 1024).ShouldBe("all");
        Describe("a IN (1,1/0)").ShouldBe("all");
        Describe(string.Join(" OR ", Enumerable.Range(1, 10000).Select(i => "a=" + i)))
            .ShouldBe("a IN (1, 2, 3, 4, 5, 6, 7, 8), ...; ranges=10000");

        SqlSelectPlan Bind(string condition)
        {
            var request = SqlQueryRequest.FromSql("SELECT a FROM t WHERE " + condition);
            return new SqlPlanner(database.Catalog, request.Parameters)
                .Plan(request.Statement.SqlExpression).ShouldBeOfType<SqlSelectPlan>();
        }

        string Describe(string sql, Truth truth = Truth.True, string name = "ab", long budget = 64L << 20)
        {
            var index = indexes.Single(i => i.Name == name);
            var keys = Build(table, index, 0, Bind(sql).Where!, evaluator, database.Catalog.DefaultCollation,
                CancellationToken.None, budget, wanted: truth);
            return keys.IsAll ? "all" : keys.Count == 0 ? "none" : SqlPlanner.DescribeKeys(new(index, keys));
        }

        void Check(string sql, string yes, string no, string unknown, string name = "ab")
        {
            Describe(sql, Truth.True, name).ShouldBe(yes, sql + " TRUE");
            Describe(sql, Truth.False, name).ShouldBe(no, sql + " FALSE");
            Describe(sql, Truth.Unknown, name).ShouldBe(unknown, sql + " UNKNOWN");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Set cost compares all visits and limits observations to sixteen ranges")]
    public async Task Cost_DenseAndSparseSets_ShouldChooseByWork()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("cost-keys", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT PRIMARY KEY,k INT,v INT)");
        await Execute(session, "INSERT INTO t SELECT n, CASE WHEN n<990 THEN 0 ELSE n END,n FROM GENERATE_SERIES(1,1000) AS g(n)");
        await Execute(session, "CREATE INDEX ix ON t(k)");

        // Act and assert
        await Check("k<>0", "seek:ix", 11);
        await Check("k<>999", "scan", 1000);
        await Check("id>5", "scan", 1000);
        await Check("id IN (" + string.Join(',', Enumerable.Range(1, 400)) + ")", "seek:PrimaryKey_t_id_0", 400);
        await Check("id IN (" + string.Join(',', Enumerable.Range(1, 900)) + ")", "scan", 1000);
        string scattered = "k IN (" + string.Join(',', Enumerable.Range(981, 30)) + ")";
        await Check(scattered, "seek:ix", 11);
        var explanation = await Rows(session, "EXPLAIN SELECT v FROM t WHERE " + scattered);
        var detail = explanation.Single(row => Equals(row[2], "IndexSeek"))[5]!.ToString()!;
        detail.ShouldContain("ranges=30");
        detail.ShouldContain("estimate_kind=sampled");
        await Execute(session, "CREATE TABLE tiny(id INT PRIMARY KEY,v INT)");
        await Execute(session, "INSERT INTO tiny VALUES(1,1),(2,2),(3,3)");
        await Rows(session, "SELECT v FROM tiny WHERE id IN (1,2,3)");
        session.LastStatementMetrics!.AccessPath.ShouldStartWith("seek:");

        await Execute(session, "CREATE INDEX full_cover ON t(v) INCLUDE(id)");
        await Check("id=3", "seek:PrimaryKey_t_id_0", 1);

        async Task Check(string sql, string path, long reads)
        {
            await Rows(session, "SELECT v FROM t WHERE " + sql);
            session.LastStatementMetrics!.AccessPath.ShouldBe(path, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads, sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Independent query values bind once before the table opens")]
    public async Task ExecuteAsync_IndependentValues_ShouldRespectEmptyNullAndRepeatedInputs()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("query-keys", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(id INT PRIMARY KEY,v INT)");
        await Execute(session, "INSERT INTO t SELECT n,n FROM GENERATE_SERIES(1,1000) AS g(n)");
        await Execute(session, "CREATE TABLE s(k NUMERIC)");
        await Execute(session, "INSERT INTO s VALUES(2),(2),(4),(5.5),(NULL)");

        // Act and assert
        const string read = "SELECT id FROM t WHERE ";
        await Check("id IN (SELECT k FROM s)", 7, [2, 4]);
        await Check("id = ANY(SELECT k FROM s)", 7, [2, 4]);
        await Check("id <= ALL(SELECT k FROM s WHERE k IS NOT NULL)", 7, [1, 2]);
        await Check("id NOT IN (SELECT k FROM s)", 5, []);
        await Check("id = (SELECT k FROM s WHERE k<0)", 5, []);
        await Check("id IN (SELECT k FROM s WHERE k<0)", 5, []);
        await Check("id <> ALL(SELECT k FROM s WHERE k<0)", 1005, [.. Enumerable.Range(1, 1000)]);
        await Check("id IN (SELECT id FROM t)", 2000, [.. Enumerable.Range(1, 1000)]);
        session.LastStatementMetrics!.AccessPath.ShouldBe("scan");
        var explanation = await Rows(session, "EXPLAIN " + read + "id IN (SELECT 1/0 FROM s)");
        explanation.ShouldContain(row => Equals(row[5], "id IN (SELECT ...); chosen=when_lists_are_read"));
        await Should.ThrowAsync<DatabaseException>(() => Rows(session, read + "id IN (SELECT 1/0 FROM s)"));
        var actual = await Rows(session, "EXPLAIN ANALYZE " + read + "id IN (SELECT k FROM s)");
        actual.ShouldContain(row => Equals(row[2], "IndexOnlyScan") && row[5]!.ToString()!.Contains("ranges=2"));
        await Execute(session, "CREATE VIEW listed AS SELECT id FROM t WHERE id IN (SELECT k FROM s)");
        var listed = await Rows(session, "SELECT id FROM listed");
        listed.Select(row => (int)row[0]!).Order().ToArray().ShouldBe([2, 4]);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1005);
        await Execute(session, """
            CREATE FUNCTION listed_count() RETURNS BIGINT STABLE
            RETURN (SELECT COUNT(*) FROM t WHERE id IN (SELECT k FROM s))
            """);
        (await Rows(session, "SELECT listed_count()")).Single()[0].ShouldBe(2L);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(1005);
        var nested = await Rows(session, """
            SELECT s.k,(SELECT COUNT(*) FROM t WHERE v>=s.k AND id IN (SELECT k FROM s)) FROM s
            WHERE s.k IS NOT NULL ORDER BY s.k
            """);
        nested.Select(row => (long)row[1]!).ToArray().ShouldBe([2, 2, 1, 0]);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(18);
        var changed = await Rows(session, "UPDATE t SET v=v+1000 WHERE id IN (SELECT v FROM t WHERE id IN (1,2)) RETURNING id");
        changed.Select(row => (int)row[0]!).ToArray().ShouldBe([1, 2]);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(4);

        // The list fits in the statement, but its 200 point ranges exceed one sixteenth.
        await using var small = SqlDatabaseEngine.Create("limited-keys", new() { StatementMemoryBudget = 262144 });
        var limited = await small.CreateDatabaseAsync("db", CancellationToken.None);
        await using var reader = await limited.CreateSessionAsync(CancellationToken.None);
        await Execute(reader, "CREATE TABLE t(id INT PRIMARY KEY)");
        for (int start = 1; start <= 1000; start += 50)
        { await Execute(reader, $"INSERT INTO t SELECT n FROM GENERATE_SERIES({start},{start + 49}) AS g(n)"); }
        var result = await Rows(reader, read + "id IN (SELECT id FROM t WHERE id<=200)");
        result.Select(row => (int)row[0]!).Order().ToArray().ShouldBe(Enumerable.Range(1, 200).ToArray());
        reader.LastStatementMetrics!.AccessPath.ShouldBe("scan");
        reader.LastStatementMetrics.RecordsExamined.ShouldBe(1200);

        async Task Check(string sql, long reads, int[] expected)
        {
            (await Rows(session, read + sql)).Select(row => (int)row[0]!).Order().ToArray().ShouldBe(expected, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads, sql);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LIKE and IEEE bounds use the order of the encoded column")]
    public async Task ExecuteAsync_PrefixAndFloatBounds_ShouldVisitOnlyTheirClasses()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("encoded-keys", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, """
            CREATE TABLE z(id INT,v TEXT COLLATE case_insensitive,b TEXT COLLATE binary,c CHAR(5),g DOUBLE PRECISION)
            """);
        await Execute(session, """
            INSERT INTO z VALUES (1,'Ÿxx','ab%','ab',CAST('NaN' AS DOUBLE PRECISION)),
                (2,'ÿ','ab_c','ab c',CAST('-0' AS DOUBLE PRECISION)),(3,'ŷ','AB','ac',0),
                (4,'y','ab','ad',1.5),(5,NULL,NULL,NULL,NULL)
            """);
        await Execute(session, "CREATE INDEX zv ON z(v DESC NULLS LAST)");
        await Execute(session, "CREATE INDEX zb ON z(b)");
        await Execute(session, "CREATE INDEX zc ON z(c DESC)");
        await Execute(session, "CREATE INDEX zg ON z(g)");

        // Act and assert
        await Check("v LIKE 'Ÿ%'", 2, [1, 2]);
        await Check("v ILIKE 'Ÿ%'", 2, [1, 2]);
        await Check("v COLLATE binary LIKE 'Ÿ%'", 5, [1]);
        await Check("b ILIKE 'ab%'", 5, [1, 2, 3, 4]);
        await Check("b LIKE 'ab!%%' ESCAPE '!'", 1, [1]);
        await Check("b LIKE 'ab!_c' ESCAPE '!'", 1, [2]);
        await Check("c LIKE 'ab %'", 2, [1, 2]);
        await Check("c>=ALL(ARRAY['ab '])", 5, [2, 3, 4]);
        await Check("g=0", 2, [2, 3]);
        await Check("g<0", 1, [1]);
        await Check("g=CAST('NaN' AS REAL)", 1, [1]);
        await Check("g<ANY(ARRAY[CAST('NaN' AS REAL)])", 3, [2, 3, 4]);
        await Execute(session, "ALTER TABLE z ADD COLUMN wide BIGINT");
        await Execute(session, "UPDATE z SET wide = 9007199254740991 + CAST(id AS BIGINT)");
        await Execute(session, "CREATE INDEX zw ON z(wide DESC)");
        await Check("wide=ANY(ARRAY[CAST('9007199254740992' AS DOUBLE PRECISION)])", 2, [1, 2]);
        await Check("wide>ALL(ARRAY[CAST('9007199254740992' AS DOUBLE PRECISION)])", 3, [3, 4, 5]);
        await Should.ThrowAsync<DatabaseException>(() => Rows(session, "SELECT id FROM z WHERE g IN (1,1/0)"));
        var request = SqlQueryRequest.FromSql("SELECT id FROM z WHERE b=@bad",
            new Dictionary<string, object?> { ["bad"] = "\ud800" });
        var plan = new SqlPlanner(database.Catalog, request.Parameters)
            .Plan(request.Statement.SqlExpression).ShouldBeOfType<SqlSelectPlan>();
        plan.Access.ShouldBeOfType<SqlScanPath>();

        async Task Check(string sql, long reads, int[] expected)
        {
            var rows = await Rows(session, "SELECT id FROM z WHERE " + sql);
            rows.Select(row => (int)row[0]!).Order().ToArray().ShouldBe(expected, sql);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads, sql);
        }
    }
}
