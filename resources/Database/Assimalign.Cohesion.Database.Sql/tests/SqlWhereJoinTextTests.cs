using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Relates tables by text in WHERE. The text of a derived table can hold half of a surrogate pair, which no comparison accepts.
/// </summary>
public sealed class SqlWhereJoinTextTests
{
    /// <summary>
    /// Fails only in a statement that compares half of a surrogate pair. A statement without a row to compare it with runs.
    /// </summary>
    /// <param name="tables">The tables. The first one holds the value.</param>
    /// <param name="condition">The condition that relates them.</param>
    /// <param name="valid">How the joins find their rows when all text is valid.</param>
    /// <param name="invalid">How they find them when it is not.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: half of a surrogate pair fails only where it is compared")]
    [InlineData("(VALUES (@p), ('n1'), (''), ('x'), ('y')) AS a(s), {0} b", "a.s = b.s", "join-hash", "join-scan")]
    [InlineData("{0} b, (VALUES (@p), ('n1'), (''), ('x'), ('y')) AS a(s)", "a.s = b.s", "join-hash", "join-scan")]
    [InlineData("(SELECT @p || 'x' AS s FROM t) AS a, {0} b", "a.s = b.s", "join-hash", "join-scan")]
    [InlineData("(SELECT CAST(@p AS CHAR(3)) AS s FROM t) AS a, {0} b", "a.s = b.s", "join-hash", "join-scan")]
    [InlineData("(SELECT ARRAY[@p] AS s FROM t) AS a, {0} b", "a.s = b.parts", "join-hash", "join-scan")]
    [InlineData("UNNEST(ARRAY['n1', @p]) AS a(s), {0} b", "a.s = b.s", "join-hash", "join-scan")]
    // The function refuses such text as soon as it runs. A table that is known to be empty keeps it from running.
    [InlineData("REGEXP_SPLIT_TO_TABLE(@p || ',n1', ',') AS a(s), (SELECT id, s FROM t WHERE id > @from) b", "a.s = b.s",
        "join-hash", "join-scan")]
    [InlineData("(SELECT @p AS s FROM t) AS a, t c, {0} b", "a.s = b.s AND c.id = b.id", "join-scan join-hash", "join-scan join-scan")]
    [InlineData("(SELECT @p AS s FROM t) AS a, {0} b, t c", "a.s = b.s AND c.id = b.id",
        "join-hash join-seek:PrimaryKey_t_id_0", "join-scan join-seek:PrimaryKey_t_id_0")]
    [InlineData("(SELECT @p AS s FROM t) AS a, t c, {0} b", "a.s < c.s AND c.id = b.id", "join-scan join-hash", "join-scan join-hash")]
    [InlineData("(SELECT @p AS s, id FROM t) AS a, LATERAL (SELECT a.id AS n) c, {0} b", "(a.s = 'n1' OR c.n = 3) AND b.id = c.n",
        "lateral-loop join-scan", "lateral-loop join-scan")]
    [InlineData("t c, LATERAL (SELECT @p AS s, c.id AS n) a, t d, {0} b", "a.s = d.s AND b.id = d.id",
        "lateral-loop join-scan join-scan", "lateral-loop join-scan join-scan")]
    public async Task Execute_HalfSurrogatePair_ShouldFailWhereItIsCompared(string tables, string condition, string valid, string invalid)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        string other = "(SELECT id, s, ARRAY[s] AS parts FROM t WHERE id + 0 > @from)";
        string sql = $"SELECT COUNT(*) FROM {string.Format(CultureInfo.InvariantCulture, tables, other)} WHERE {condition}";
        var parameters = new Dictionary<string, object?> { ["p"] = "n2", ["from"] = 0 };

        // Act: valid text, then no row that reaches the comparison, then every row.
        _ = await RowsAsync(session, sql, parameters);
        string validPaths = Paths(session);
        parameters["p"] = "\ud800";
        parameters["from"] = 100;
        string rows = await RowsAsync(session, sql, parameters);
        string invalidPaths = Paths(session);
        parameters["from"] = 0;
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql, parameters));

        // Assert
        (validPaths, invalidPaths, rows).ShouldBe((valid, invalid, "0"), sql);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
        failure.InnerException.ShouldBeOfType<DatabaseTypeException>();
    }

    /// <summary>
    /// Compares half of a surrogate pair where the order of the conditions says it. The condition before it is false for its row.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - WHERE join text: a condition that is false before the comparison spares it")]
    public async Task ExplainAnalyze_ConditionBeforeTheComparison_ShouldSpareIt()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT COUNT(*) FROM (SELECT id, CASE id WHEN 40 THEN @p ELSE 'n1' END AS s FROM t) a, t b WHERE a.id < b.id AND a.s = b.s";
        var valid = new Dictionary<string, object?> { ["p"] = "x" };
        var invalid = new Dictionary<string, object?> { ["p"] = "\ud800" };

        // Act
        string rows = await RowsAsync(session, sql, valid), sameRows = await RowsAsync(session, sql, invalid);
        string hash = await StepAsync(valid), loop = await StepAsync(invalid);

        // Assert: four of the forty rows hold n1.
        (rows, sameRows).ShouldBe(("60", "60"));
        hash.ShouldBe($"Inner; HashJoin; estimate_kind=heuristic; hash_budget=no_spill; hash_status=fitting: {39 * 4}");
        loop.ShouldBe($"Inner; HashJoin; estimate_kind=heuristic; hash_budget=no_spill; hash_status=not_used: {40 * 40}");

        async Task<string> StepAsync(Dictionary<string, object?> parameters)
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN ANALYZE " + sql, parameters);
            string step = "";
            await foreach (var row in result.GetRowsAsync()) { if (row.GetValue(2) is "JoinStep") { step += $"{row.GetValue(5)}: {row.GetValue(7)}"; } }
            return step;
        }
    }

    /// <summary>
    /// Compares every pair of a table function that reads a document or the row before it, because its text is not there before the join.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The number of rows.</param>
    /// <param name="paths">How the joins find their rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: text that cannot be checked first stays a loop")]
    [InlineData("SELECT COUNT(*) FROM t b, JSON_TABLE('[\"n1\",\"n2\"]', '$[*]' COLUMNS (s TEXT PATH '$')) AS a WHERE a.s = b.s", "8", "join-scan")]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM JSON_TABLE('[\"n1\",\"n2\"]', '$[*]' COLUMNS (s TEXT PATH '$')) AS j) a, t b WHERE a.s = b.s",
        "8", "join-hash")]
    [InlineData("SELECT COUNT(*) FROM t c, LATERAL (SELECT c.s AS s) a, t b WHERE a.s = b.s", "160", "lateral-loop join-scan")]
    [InlineData("SELECT COUNT(*) FROM t c, LATERAL (SELECT c.s AS s) a, t b WHERE a.s = b.s AND c.id = b.id", "40", "lateral-loop join-scan")]
    public async Task Execute_TextThatCannotBeChecked_ShouldStayALoop(string sql, string expected, string paths)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        (rows, Paths(session)).ShouldBe((expected, paths), sql);
    }

    /// <summary>
    /// Compares the texts of all derived tables when one that is compared holds half of a surrogate pair. Other keys keep their hash.
    /// </summary>
    /// <param name="condition">The conditions.</param>
    /// <param name="valid">How the joins find their rows when all text is valid.</param>
    /// <param name="invalid">How they find them when the text of the last table is not.</param>
    /// <param name="expected">The number of rows without the last table's text.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: one invalid text makes loops of all joins on derived text")]
    [InlineData("a.s = b.s AND c.s = a.s", "join-hash join-hash", "join-scan join-scan", "0")]
    [InlineData("a.id = b.id AND c.s = a.s", "join-hash join-hash", "join-hash join-scan", "0")]
    [InlineData("a.s = b.s AND c.id = a.id", "join-hash join-hash", "join-hash join-hash", "4")]
    public async Task Execute_OneInvalidText_ShouldCompareTheTextOfAll(string condition, string valid, string invalid, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        string sql = "SELECT COUNT(*) FROM (SELECT id, s FROM t WHERE id + 0 < 5) a, (SELECT id, s FROM t) b, " +
            $"(SELECT id, @p AS s FROM t WHERE id + 0 = 1) c WHERE {condition} AND a.id > @from";
        var parameters = new Dictionary<string, object?> { ["p"] = "none", ["from"] = 0 };

        // Act
        string rows = await RowsAsync(session, sql, parameters), validPaths = Paths(session);
        parameters["p"] = "\ud800";
        parameters["from"] = condition.Contains("c.s", StringComparison.Ordinal) ? 40 : 0;
        string sameRows = await RowsAsync(session, sql, parameters), invalidPaths = Paths(session);

        // Assert
        (rows, validPaths).ShouldBe((expected, valid), sql);
        (sameRows, invalidPaths).ShouldBe((expected, invalid), sql);
    }

    /// <summary>
    /// Evaluates a condition that can fail only for rows of all tables, as the WHERE says.
    /// </summary>
    /// <param name="tables">The tables.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="code">The error once the table without a matching row has one.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: a condition that can fail is not evaluated without a row of each table")]
    [InlineData("(SELECT s FROM t) a, none b", "CAST(a.s AS INT) = b.id", "CS02022")]
    [InlineData("none b, (SELECT s FROM t) a", "CAST(a.s AS INT) = b.id", "CS02022")]
    [InlineData("t a, none b", "CAST(a.k AS INT) = b.id", "CS02022")]
    [InlineData("t a, none b", "a.id = b.id AND CAST(a.k AS INT) = b.id", "CS02022")]
    [InlineData("t a, none b, t c", "CAST(a.k AS INT) = b.id AND c.id = b.id", "CS02022")]
    [InlineData("none b, REGEXP_SPLIT_TO_TABLE('n1,n2,n3', ',') AS a(s)", "CAST(a.s AS INT) = b.id", "CS02022")]
    [InlineData("none b, GENERATE_SERIES(1, 3) AS a(i)", "1 / (a.i - 1) = b.id", "CS02001")]
    [InlineData("t a, none b", "ARRAY[a.id] = ARRAY[a.s] AND a.id = b.id", "CS02096")]
    [InlineData("(SELECT ARRAY[id] AS v FROM t) a, (SELECT ARRAY['n1'] AS v FROM none) b", "a.v = b.v", "CS02096")]
    [InlineData("(SELECT id FROM t) a, t b, none c", "a.id = b.id AND 10 / (a.id - b.id) > 1 AND c.id = a.id", "CS02001")]
    [InlineData("list a, list b, none c", "a.numbers <> b.words AND a.id = b.id AND c.id = a.id", "CS02096")]
    [InlineData("none c, list a, list b", "a.numbers < b.words AND a.id = b.id AND c.id = a.id", "CS02096")]
    [InlineData("list b, list a, none c", "a.numbers = b.words AND a.id = b.id AND c.id = a.id", "CS02096")]
    [InlineData("list a, list b, far c", "a.numbers <> b.words AND a.id = b.id AND c.id = a.id", "CS02096")]
    [InlineData("list b, list a, far c", "a.numbers = b.words AND a.id = b.id AND c.id = a.id", "CS02096")]
    [InlineData("t a, t b, (SELECT DISTINCT id FROM far) c", "(a.id = b.id OR 10 / (a.id - 1) = b.id) AND c.id = a.id", "CS02001")]
    public async Task Execute_ConditionThatCanFail_ShouldNotEvaluateItWithoutRows(string tables, string condition, string code)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE none (id INT PRIMARY KEY)");
        await session.ExecuteAsync("CREATE TABLE far (id INT PRIMARY KEY)");
        await session.ExecuteAsync("INSERT INTO far SELECT n FROM GENERATE_SERIES(1000, 1400) AS s(n)");
        await session.ExecuteAsync("CREATE TABLE list (id INT PRIMARY KEY, numbers INT[], words TEXT[])");
        await session.ExecuteAsync("INSERT INTO list SELECT id, ARRAY[id], ARRAY[s] FROM t");
        string sql = $"SELECT COUNT(*) FROM {tables} WHERE {condition}";

        // Act
        string rows = await RowsAsync(session, sql);
        await session.ExecuteAsync("INSERT INTO none VALUES (1)");
        await session.ExecuteAsync("INSERT INTO far VALUES (1)");
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql));

        // Assert
        rows.ShouldBe("0");
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    /// <summary>
    /// Checks the text of a derived table that was written to temporary files.
    /// </summary>
    /// <param name="last">The text of the last row.</param>
    /// <param name="path">How the join finds its rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: text in temporary files is checked too")]
    [MemberData(nameof(LastTexts), DisableDiscoveryEnumeration = true)]
    public async Task Execute_TextInTemporaryFiles_ShouldCheckEveryRow(string last, string path)
    {
        // Arrange
        string folder = Directory.CreateTempSubdirectory("where-text-").FullName;
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("where-text");
            builder.Options.TempDirectory = folder;
            builder.Options.StatementMemoryBudget = 262144;
            await using var engine = await builder.BuildAsync();
            await using var session = await SeedAsync(engine, 4000);

            // Act
            string rows = await RowsAsync(session,
                "SELECT COUNT(*) FROM (SELECT CASE id WHEN 4000 THEN @p ELSE s END AS s, id FROM t ORDER BY id) a, " +
                "(SELECT s FROM t WHERE id + 0 < 0) b WHERE a.s = b.s", new Dictionary<string, object?> { ["p"] = last });

            // Assert
            session.LastStatementMetrics.ShouldNotBeNull().Spill.ShouldNotBeNull();
            (rows, Paths(session)).ShouldBe(("0", path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// Gets a last row with valid text and one with half of a surrogate pair.
    /// </summary>
    public static TheoryData<string, string> LastTexts => new() { { "zz", "join-hash" }, { "z\ud800", "join-scan" } };

    /// <summary>
    /// Checks the text of the derived table in each run of a subquery.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - WHERE join text: each run of a correlated subquery checks its own rows")]
    public async Task Execute_CorrelatedText_ShouldCheckEachRun()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT o.id, (SELECT COUNT(*) FROM (SELECT CASE o.id WHEN 2 THEN @p ELSE s END AS s FROM t WHERE id < 9) a, " +
            "(SELECT s FROM t WHERE o.id <> @from) b WHERE a.s = b.s) AS n FROM t o WHERE o.id < 4 ORDER BY o.id";
        var parameters = new Dictionary<string, object?> { ["p"] = "\ud800", ["from"] = 2 };

        // Act: the second run holds the invalid text, first without and then with rows to compare.
        string rows = await RowsAsync(session, sql, parameters);
        parameters["from"] = 0;
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql, parameters));

        // Assert
        rows.ShouldBe("1,32;2,0;3,32");
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
    }

    /// <summary>
    /// Finds the texts that the collation of the comparison calls equal.
    /// </summary>
    /// <param name="tables">The tables.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="expected">The number of rows.</param>
    /// <param name="paths">How the joins find their rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: the collation of the comparison decides what is equal")]
    [InlineData("(VALUES ('N1'), ('n2'), (''), ('x'), ('y')) AS a(s), t b", "a.s = b.s", "4", "join-hash")]
    [InlineData("(VALUES ('N1'), ('n2'), (''), ('x'), ('y')) AS a(s), t b", "a.s = b.s COLLATE case_insensitive", "8", "join-hash")]
    [InlineData("(VALUES ('N1'), ('n2'), (''), ('x'), ('y')) AS a(s), t b", "a.s COLLATE case_insensitive = b.s", "8", "join-hash")]
    [InlineData("(VALUES ('N1'), ('n2'), (''), ('x'), ('y')) AS a(s), t b", "a.s = b.k", "4", "join-hash")]
    [InlineData("t a, large b", "a.s = b.s", "0", "join-hash")]
    [InlineData("t a, large b", "a.s = b.s COLLATE case_insensitive", "160", "join-hash")]
    [InlineData("t a, large b", "a.k = b.k", "0", "join-hash")]
    [InlineData("t a, large b", "a.k = b.k COLLATE case_insensitive AND a.id = b.id", "40", "join-hash")]
    [InlineData("t a, large b, t c", "a.s = b.s COLLATE case_insensitive AND c.s = a.s AND c.id = b.id", "160", "join-hash join-hash")]
    public async Task Execute_Collation_ShouldDecideWhatIsEqual(string tables, string condition, string expected, string paths)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE large (id INT PRIMARY KEY, s TEXT, k CHAR(6))");
        await session.ExecuteAsync("INSERT INTO large SELECT id, UPPER(s), UPPER(k) FROM t");

        // Act
        string rows = await RowsAsync(session, $"SELECT COUNT(*) FROM {tables} WHERE {condition}");

        // Assert
        (rows, Paths(session)).ShouldBe((expected, paths), condition);
    }

    /// <summary>
    /// Finds rows by an index on text for a comparison of the same collation. For another one the index misses rows.
    /// </summary>
    /// <param name="tables">The tables.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="expected">The number of rows.</param>
    /// <param name="paths">How the joins find their rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: an index serves only a comparison of its own collation")]
    [InlineData("t a, named b", "a.s = b.s", "0", "join-seek:named_s")]
    [InlineData("t a, named b", "a.s = b.s COLLATE case_insensitive", "4", "join-scan")]
    [InlineData("t a, named b", "a.s = b.u COLLATE case_insensitive", "4", "join-seek:named_u")]
    [InlineData("named b, t a", "a.s = b.s COLLATE case_insensitive", "4", "join-scan")]
    [InlineData("t a, named b, t c", "a.s = b.s COLLATE case_insensitive AND c.id = b.id", "4", "join-scan join-seek:PrimaryKey_named_id_0")]
    [InlineData("t a, named b, t c", "a.s = b.u COLLATE case_insensitive AND c.id = b.id", "4", "join-seek:named_u join-seek:PrimaryKey_t_id_0")]
    public async Task Execute_IndexOnText_ShouldServeItsOwnCollation(string tables, string condition, string expected, string paths)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE named (id INT PRIMARY KEY, s TEXT, u TEXT COLLATE case_insensitive)");
        await session.ExecuteAsync("INSERT INTO named SELECT n, v, v FROM (SELECT n, CASE WHEN n > 40 THEN 'n' || n ELSE 'N' || MOD(n, 10) END AS v " +
            "FROM GENERATE_SERIES(1, 400) AS g(n)) AS q");
        await session.ExecuteAsync("CREATE INDEX named_s ON named (s)");
        await session.ExecuteAsync("CREATE INDEX named_u ON named (u)");

        // Act
        string rows = await RowsAsync(session, $"SELECT COUNT(*) FROM {tables} WHERE {condition} AND a.id = 1");

        // Assert
        (rows, Paths(session)).ShouldBe((expected, paths), condition);
    }

    /// <summary>
    /// Joins the rows of a recursive query, which come one at a time. A row with half of a surrogate pair fails only where it is compared.
    /// </summary>
    /// <param name="tables">The tables beside the recursive query.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="index">The column of an index, or nothing.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - WHERE join text: a row of a recursive query fails only where its text is compared")]
    [InlineData("t c, none b", "r.s = c.s AND b.id = c.id", "")]
    [InlineData("t c, none b", "r.s = c.s AND b.id = c.id", "s")]
    [InlineData("t c, none b", "r.s < c.s AND b.id = c.id", "")]
    [InlineData("LATERAL (SELECT r.n AS n) l, t c, none b", "r.s = c.s AND b.id = c.id AND l.n = r.n", "")]
    [InlineData("t c, LATERAL (SELECT c.id AS n) l, none b", "r.s = c.s AND b.id = l.n", "")]
    public async Task Execute_RecursiveText_ShouldFailWhereItIsCompared(string tables, string condition, string index)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("where-text", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE none (id INT PRIMARY KEY)");
        if (index.Length != 0) { await session.ExecuteAsync($"CREATE INDEX t_{index} ON t ({index})"); }
        string sql = "WITH RECURSIVE r AS (SELECT 1 AS n, @p AS s UNION ALL SELECT n + 1, s FROM r WHERE n < 3) " +
            $"SELECT COUNT(*) FROM r, {tables} WHERE {condition}";
        var valid = new Dictionary<string, object?> { ["p"] = "n1" };
        var invalid = new Dictionary<string, object?> { ["p"] = "\ud800" };

        // Act: no row reaches the comparison while a table is empty.
        string rows = await RowsAsync(session, sql, invalid);
        await session.ExecuteAsync("INSERT INTO none VALUES (1)");
        string validRows = await RowsAsync(session, sql, valid);
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql, invalid));

        // Assert
        (rows, validRows).ShouldBe(("0", condition.Contains('<', StringComparison.Ordinal) ? "0" : "3"), sql);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
    }

    private static string Paths(SqlDatabaseSession session) => string.Join(' ', session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths);

    // The text is n0 to n9, each of them four times.
    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine, int count = 40)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, s TEXT, k CHAR(6))");
        for (int first = 1; first <= count; first += 500)
        {
            await session.ExecuteAsync("INSERT INTO t SELECT n, 'n' || MOD(n, 10), 'n' || MOD(n, 10) " +
                $"FROM GENERATE_SERIES({first}, {Math.Min(count, first + 499)}) AS g(n)");
        }
        return session;
    }

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount)
                .Select(column => Convert.ToString(row.GetValue(column) ?? "NULL", CultureInfo.InvariantCulture))));
        }
        return string.Join(';', rows);
    }
}
