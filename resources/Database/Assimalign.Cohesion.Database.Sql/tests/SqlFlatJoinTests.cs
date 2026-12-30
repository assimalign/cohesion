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
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks the boundary between the tables whose order the search chooses and the steps that keep their order.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlFlatJoinTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Only a condition that rejects the missing row requires a partner")]
    [InlineData("b.id = 1", true, 1, "b,a", 2)]
    [InlineData("b.id IS NOT NULL", true, 3, "(b,a)", 7)]
    [InlineData("b.id IN (1, 3)", true, 2, "(b,a)", 4)]
    [InlineData("b.v LIKE 'x%'", true, 2, "(b,a)", 6)]
    [InlineData("b.id BETWEEN 1 AND 2", true, 2, "(b,a)", 4)]
    [InlineData("(b.id = 1) IS TRUE", true, 1, "b,a", 2)]
    [InlineData("(b.id = 1) IS NOT UNKNOWN", true, 3, "(b,a)", 7)]
    [InlineData("NOT (b.id <> 1)", true, 1, "b,a", 2)]
    [InlineData("b.id = 1 OR b.k = 2", true, 2, "(b,a)", 6)]
    [InlineData("b.id IS NULL", false, 98, "(a,b)", 104)]
    [InlineData("COALESCE(b.id, 1) = 1", false, 99, "(a,b)", 104)]
    [InlineData("NOT (b.id IS NOT NULL)", false, 98, "(a,b)", 104)]
    [InlineData("b.id = 1 OR a.id = 3", false, 2, "(a,b)", 104)]
    [InlineData("b.id IS DISTINCT FROM 1", false, 100, "(a,b)", 104)]
    [InlineData("b.id = 1 AND 1 / COALESCE(b.id, 0) = 1", true, 1, "b,a", 2)]
    public async Task ExecuteAsync_AddedRow_ShouldRequireProof(string condition, bool required, int count, string order, int reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("added-row", new());
        await using var session = await SeedAsync(engine);
        string sql = $"SELECT a.id FROM a LEFT JOIN b ON b.k=a.id WHERE {condition}";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        result.Length.ShouldBe(count);
        Order(plan).ShouldBe(order);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
        Steps(plan).Single().ShouldStartWith(required ? "Inner;" : "LeftOuter;");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A required partner can require one in each preceding step")]
    [InlineData("a LEFT JOIN b USING(id) LEFT JOIN c ON c.id=b.id WHERE c.id=2", "a,b,c")]
    [InlineData("a LEFT JOIN b USING(id) JOIN c ON c.id=b.id WHERE c.id=2", "a,b,c")]
    [InlineData("a NATURAL LEFT JOIN c LEFT JOIN b ON b.id=c.id WHERE b.id=2", "a,c,b")]
    public async Task ExecuteAsync_RequiredChain_ShouldReduceEveryStep(string from, string order)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("required-chain", new());
        await using var session = await SeedAsync(engine);
        string sql = "SELECT a.id FROM " + from;

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        Order(plan).ShouldBe(order);
        Steps(plan).Count(step => step.StartsWith("Inner;", StringComparison.Ordinal)).ShouldBe(2);
        result.Single().Single().ShouldBe(2);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An independent inner step can precede optional or derived rows")]
    [InlineData("a LEFT JOIN b ON b.k=a.id JOIN c ON c.id=a.id", "", "((c,a),b)", "1,1|1,2|2,3|3,", 10)]
    [InlineData("a LEFT JOIN b ON b.k=a.id JOIN c ON c.id=a.id", " AND b.id IS NULL", "((c,a),b)", "3,", 10)]
    [InlineData("a LEFT JOIN b ON b.k=a.id AND b.id>8 JOIN c ON c.id=a.id", "", "((c,a),b)", "1,|2,|3,", 6)]
    [InlineData("a LEFT JOIN (SELECT id,k FROM b) b ON b.k=a.id JOIN c ON c.id=a.id", "", "((c,a),b)", "1,1|1,2|2,3|3,", 10)]
    [InlineData("a JOIN (SELECT id,k FROM b) b ON b.k=a.id JOIN c ON c.id=a.id", "", "((c,a),b)", "1,1|1,2|2,3", 10)]
    [InlineData("a JOIN (b JOIN c ON c.id=b.k) ON a.id=b.k", "", "((b,c),a)", "1,1|1,2|2,3", 10)]
    [InlineData("a LEFT JOIN b ON b.k=a.id JOIN c ON c.id=a.id LEFT JOIN b d ON d.id=b.id", "", "(((c,a),b),d)", "1,1|1,2|2,3|3,", 13)]
    [InlineData("a JOIN c ON c.id=a.id LEFT JOIN b ON b.k=a.id", "", "((c,a),b)", "1,1|1,2|2,3|3,", 10)]
    public async Task ExecuteAsync_MixedSteps_ShouldVisitOnlyTheirInputs(string from, string extra, string order, string expected, int reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("mixed-steps", new());
        await using var session = await SeedAsync(engine);
        string sql = $"SELECT a.id,b.id FROM {from} WHERE c.id<=3{extra} ORDER BY a.id,b.id";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        string.Join('|', result.Select(row => string.Join(',', row))).ShouldBe(expected);
        Order(plan).ShouldBe(order);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The exact limit counts only the tables that can change places")]
    [InlineData(8, "exact_dp")]
    [InlineData(9, "greedy_connected")]
    public async Task ExecuteAsync_SparseGroup_ShouldCountMovableInputs(int movable, string method)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("sparse-join", new());
        await using var session = await SeedAsync(engine);
        string sql = "SELECT t0.id FROM b t0" + string.Concat(Enumerable.Range(1, 63).Select(i =>
            $" {(i <= 64 - movable ? "LEFT " : "")}JOIN b t{i} ON t{i}.id=t0.id"));

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        result.Select(row => (int)row[0]!).Order().ShouldBe([1, 2, 3, 4]);
        plan.ShouldContain(row => row[5] != null && row[5]!.ToString()!.Contains(method, StringComparison.Ordinal));
        Order(plan).Replace("(", "").Replace(")", "").Split(',').Order().ShouldBe(
            Enumerable.Range(0, 64).Select(i => $"t{i}").Order());
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(256);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The rows of a derived table find their partners through an index")]
    [InlineData("(SELECT id FROM a WHERE id<=40) p JOIN detail d", "(p,d)")]
    [InlineData("detail d JOIN (SELECT id FROM a WHERE id<=40) p", "(p,d)")]
    public async Task ExecuteAsync_ProjectedKey_ShouldProbeTheStoredPartner(string inputs, string order)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("projected-key", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "INSERT INTO a SELECT n,n FROM GENERATE_SERIES(101,20000) g(n)");
        await Execute(session, "CREATE TABLE detail(k INT, n INT)");
        await Execute(session, "INSERT INTO detail SELECT MOD(n,20000)+1,n FROM GENERATE_SERIES(1,60000) g(n)");
        await Execute(session, "CREATE INDEX detail_key ON detail(k)");
        string sql = $"SELECT p.id,d.n FROM {inputs} ON d.k=p.id ORDER BY d.n";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        Order(plan).ShouldBe(order);
        result.Select(row => (int)row[1]!).ShouldBe(Enumerable.Range(1, 60000).Where(n => n % 20000 < 40));
        session.LastStatementMetrics!.JoinAccessPaths.ShouldContain("join-seek:detail_key");
        session.LastStatementMetrics.RecordsExamined.ShouldBe(160);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An input without storage can drive the first probe")]
    [InlineData("(SELECT id FROM b) b JOIN a ON a.id=b.id", 4, "(b,a)", 8)]
    [InlineData("GENERATE_SERIES(1,4) b(id) JOIN a ON a.id=b.id", 4, "b,a", 4)]
    [InlineData("INFORMATION_SCHEMA.TABLES b JOIN a ON a.id=1 WHERE b.TABLE_NAME='a'", 1, "(a,b)", 1)]
    public async Task ExecuteAsync_FirstInputWithoutIndex_ShouldCompareBothDrivers(string from, int count, string order, int reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("first-input", new());
        await using var session = await SeedAsync(engine);
        string sql = "SELECT a.id FROM " + from;

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        result.Select(row => (int)row[0]!).Order().ShouldBe(Enumerable.Range(1, count));
        Order(plan).ShouldBe(order);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Only an empty required input ends a flat join")]
    [InlineData("a", 0)]
    [InlineData("b", 3)]
    [InlineData("c", 0)]
    public async Task ExecuteAsync_EmptyInput_ShouldCheckTheAddingStep(string empty, int count)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("empty-input", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "DELETE FROM " + empty);
        const string sql = "SELECT a.id FROM a LEFT JOIN b ON b.k=a.id AND b.id>0 JOIN c ON c.id=a.id WHERE c.id<=3";

        // Act
        var plan = await Rows(session, "EXPLAIN " + sql);
        var result = await Rows(session, sql);

        // Assert
        result.Select(row => (int)row[0]!).Order().ShouldBe(Enumerable.Range(1, count));
        Order(plan).ShouldBe(empty == "a" ? "((a,b),c)" : "((c,a),b)");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(count * 2);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A sequence in a right group runs once per matching pair")]
    public async Task ExecuteAsync_SequenceInRightGroup_ShouldKeepCallCount()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("right-group", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE SEQUENCE s");
        const string sql = "SELECT a.id FROM a CROSS JOIN (b JOIN c ON b.id=c.id AND nextval('s')>0) WHERE a.id<=3";

        // Act
        var rows = await Rows(session, sql);
        var calls = await Rows(session, "SELECT currval('s')");

        // Assert
        rows.Length.ShouldBe(12);
        calls.Single().Single().ShouldBe(4L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failing condition waits for the whole written prefix")]
    [InlineData("a JOIN b ON a.id=b.k AND 1/(a.id-3)>0 JOIN c ON c.id=a.id", false, "((b,a),c)", 7)]
    [InlineData("a JOIN b ON a.id=b.k JOIN c ON c.id=a.id AND 1/(a.id-3)>0", false, "((c,a),b)", 9)]
    [InlineData("a JOIN (b JOIN c ON c.id=b.k) ON a.id=c.id AND 1/(a.id-3)>0", false, "((c,b),a)", 107)]
    [InlineData("a JOIN b ON a.id=b.k AND 1/(a.id-2)>0 JOIN c ON c.id=a.id", true, "((b,a),c)", 7)]
    [InlineData("a JOIN b ON a.id=b.k JOIN c ON c.id=a.id AND 1/(a.id-2)>0", true, "((c,a),b)", 7)]
    [InlineData("a LEFT JOIN b ON a.id=b.k JOIN c ON c.id=a.id AND 1/COALESCE(b.id,0)>0", true, "((a,b),c)", 10)]
    [InlineData("a JOIN (SELECT k FROM b) b ON b.k=a.id JOIN c ON c.id=a.id AND 1/(a.id-3)>0", false, "((b,a),c)", 10)]
    public async Task ExecuteAsync_ThrowingTerm_ShouldSeeOnlyEligibleRows(string from, bool fails, string order, int reads)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-errors", new());
        await using var session = await SeedAsync(engine);
        string sql = "SELECT a.id FROM " + from + " WHERE c.id<=3";

        // Act / Assert
        var plan = await Rows(session, "EXPLAIN " + sql);
        if (fails)
        {
            var error = await Should.ThrowAsync<DatabaseException>(() => Rows(session, sql));
            error.Diagnostics.Single().Code.ShouldBe("CS02001");
        }
        else { (await Rows(session, sql)).ShouldBeEmpty(); }
        Order(plan).ShouldBe(order);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(reads);
        plan.ShouldContain(row => row[5] != null && row[5]!.ToString()!.Contains("join_search=exact_dp"));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The plan cache checks the size of every input of an ON join")]
    [InlineData("JOIN")]
    [InlineData("LEFT JOIN")]
    public async Task ExecuteAsync_CachedJoin_ShouldRepriceGrowingInput(string join)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("join-growth", new());
        await using var session = await SeedAsync(engine);
        await Execute(session, "CREATE TABLE growing(id INT PRIMARY KEY)");
        await Execute(session, "INSERT INTO growing SELECT n FROM GENERATE_SERIES(1,10) g(n)");
        string sql = $"SELECT a.id,c.id FROM a {join} growing c ON c.id=a.k";
        var searches = new List<SqlSearchedJoinPlan>();
        var hits = new List<bool>();
        SqlPlanExecutor.JoinSearchCompleted = searches.Add;
        session.Database.PlanCache.Planned = (_, hit) => hits.Add(hit);
        try
        {
            // Act
            int initial = (await Rows(session, sql)).Length;
            (await Rows(session, sql)).Length.ShouldBe(initial);
            await Execute(session, "INSERT INTO growing SELECT n FROM GENERATE_SERIES(11,100000) g(n)");
            int grown = (await Rows(session, sql)).Length;
            (await Rows(session, sql)).Length.ShouldBe(grown);
            // The first table can double without changing any part of its capped count.
            await Execute(session, "INSERT INTO a SELECT n,n FROM GENERATE_SERIES(101,3000) g(n)");
            (await Rows(session, sql)).Length.ShouldBe(3000);
            (await Rows(session, sql)).Length.ShouldBe(3000);
            await Execute(session, "INSERT INTO a SELECT n,n FROM GENERATE_SERIES(3001,6000) g(n)");
            (await Rows(session, sql)).Length.ShouldBe(6000);
            (await Rows(session, sql)).Length.ShouldBe(6000);

            // Assert
            initial.ShouldBe(join == "JOIN" ? 10 : 100);
            grown.ShouldBe(100);
            hits.ShouldBe([false, true, false, true, false, true, false, true]);
            searches.Count.ShouldBe(4);
            searches[0].InputSizes![1].ShouldBe(10);
            searches[1].InputSizes![1].ShouldBeGreaterThan(50000);
            searches[1].Steps.Single().Access.ShouldNotBeNull();
            searches[3].InputEstimates![0].ShouldBe(searches[2].InputEstimates![0]);
            searches[3].InputSizes![0].ShouldBe(2 * searches[2].InputSizes![0]);
        }
        finally
        {
            SqlPlanExecutor.JoinSearchCompleted = null;
            session.Database.PlanCache.Planned = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A wide LEFT hash restarts before delivery and releases memory on error")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WideLeftHash_ShouldReleaseEveryBuffer(bool files)
    {
        // Arrange
        string? directory = files ? Directory.CreateTempSubdirectory("left-hash-").FullName : null;
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("left-restart");
            builder.Options.StatementMemoryBudget = 60000;
            if (directory is not null) { builder.Options.TempDirectory = directory; }
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            await using var session = await SeedAsync(engine);
            await Execute(session, "CREATE TABLE wide(id INT PRIMARY KEY, body VARCHAR(600))");
            await Execute(session, "INSERT INTO wide SELECT n,RPAD('n',500,'x') FROM GENERATE_SERIES(1,70) g(n)");
            const string from = " FROM a LEFT JOIN wide ON a.id=wide.id";
            const string sql = "SELECT a.id, CHAR_LENGTH(wide.body)" + from;

            // Act
            var plan = await JoinPlan.RunAsync(session, sql);
            var result = await Rows(session, sql);
            var error = await Should.ThrowAsync<DatabaseException>(() =>
                Rows(session, "SELECT 1/(a.id-87), CHAR_LENGTH(wide.body)" + from));

            // Assert
            plan.ShouldContain("wide hash (unused) >> a scan, wide by key");
            result.Select(row => (int)row[0]!).Order().ShouldBe(Enumerable.Range(1, 100));
            result.Count(row => row[1] is not null).ShouldBe(70);
            error.Diagnostics.Single().Code.ShouldBe("CS02001");
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            if (directory is not null) { Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ShouldBeEmpty(); }
        }
        finally { if (directory is not null) { Directory.Delete(directory, recursive: true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Random flat and grouped joins agree with a written-order loop")]
    [InlineData(262144, true)]
    [InlineData(1048576, true)]
    [InlineData(1048576, false)]
    public async Task ExecuteAsync_RandomSteps_ShouldMatchWrittenOrder(int budget, bool files)
    {
        // Arrange
        string? directory = files ? Directory.CreateTempSubdirectory("flat-joins-").FullName : null;
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("random-joins");
            builder.Options.StatementMemoryBudget = budget;
            if (directory is not null) { builder.Options.TempDirectory = directory; }
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            await using var session = await SeedAsync(engine);
            var database = session.Database;
            var random = new Random(2709);
            var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
            var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
            int reordered = 0;
            try
            {
                for (int round = 0; round < 120; round++)
                {
                    int count = 2 + round % 5;
                    string from = "b t0";
                    var filters = new List<string>();
                    for (int i = 1; i < count; i++)
                    {
                        string right = random.Next(5) == 0 ? $"(SELECT id,k FROM b) t{i}" : $"b t{i}";
                        string on = $"t{random.Next(i)}.k=t{i}.{(random.Next(2) == 0 ? "id" : "k")}";
                        switch (random.Next(5))
                        {
                            case 0: from += $" LEFT JOIN {right} ON {on}"; break;
                            case 1: from += $" CROSS JOIN {right}"; filters.Add(on); break;
                            case 2 when i + 1 < count:
                                from += $" JOIN ({right} JOIN b t{i + 1} ON t{i}.k=t{i + 1}.k) ON {on}";
                                i++;
                                break;
                            default: from += $" JOIN {right} ON {on}"; break;
                        }
                    }
                    if (random.Next(2) == 0) { filters.Add($"t{random.Next(count)}.id IS NULL OR t0.id<=2"); }
                    string sql = "SELECT " + string.Join(',', Enumerable.Range(0, count).Select(i => $"t{i}.id")) +
                        " FROM " + from + (filters.Count == 0 ? "" : " WHERE (" + string.Join(") AND (", filters) + ")");
                    var statement = SqlQueryRequest.FromSql(sql).Statement.SqlExpression;
                    var written = new SqlPlanner(database.Catalog, null) { KeepWrittenJoinForTest = true }.Plan(statement);
                    var bound = new SqlPlanner(database.Catalog, null).Plan(statement);

                    // Act
                    var chosen = executor.Cost(bound, new SqlStatementContext(transaction, database.Coordinator).WithSession(session), CancellationToken.None);
                    var expected = await ReadAsync(written);
                    var actual = await ReadAsync(chosen);

                    // Assert
                    actual.ShouldBe(expected, sql);
                    if (chosen is SqlSearchedJoinPlan { Reordered: true }) { reordered++; }
                }
                reordered.ShouldBePositive();

                async Task<string[]> ReadAsync(SqlPlan plan)
                {
                    var rows = new List<string>();
                    await using var result = (DatabaseResultSet)await executor.ExecuteAsync(plan,
                        new SqlStatementContext(transaction, database.Coordinator).WithSession(session), CancellationToken.None);
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                    { rows.Add(string.Join('|', Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
                    return rows.Order(StringComparer.Ordinal).ToArray();
                }
            }
            finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }
            if (directory is not null) { Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ShouldBeEmpty(); }
        }
        finally { if (directory is not null) { Directory.Delete(directory, recursive: true); } }
    }

    private static IEnumerable<string> Steps(object?[][] rows) => rows.Where(row => row[2] is "JoinStep").Select(row => (string)row[5]!);

    private static string Order(object?[][] plan)
        => plan.Select(row => row[5]).OfType<string>().Single(detail => detail.Contains("chosen_order=", StringComparison.Ordinal))
            .Split("chosen_order=")[1].Split(';')[0];

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY, k INT)");
        await Execute(session, "CREATE TABLE b(id INT PRIMARY KEY, k INT, v TEXT)");
        await Execute(session, "CREATE TABLE c(id INT PRIMARY KEY, k INT)");
        await Execute(session, "INSERT INTO a SELECT n,n FROM GENERATE_SERIES(1,100) g(n)");
        await Execute(session, "INSERT INTO b VALUES(1,1,'x'),(2,1,'x'),(3,2,'y'),(4,NULL,'x')");
        await Execute(session, "INSERT INTO c SELECT n,n FROM GENERATE_SERIES(1,100) g(n)");
        await Execute(session, "CREATE INDEX bk ON b(k)");
        return session;
    }
}
