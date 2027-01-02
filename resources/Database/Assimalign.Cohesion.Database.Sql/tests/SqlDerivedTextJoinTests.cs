using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Covers joins on the text of derived tables, common tables, views, VALUES lists and table functions.
/// </summary>
public sealed class SqlDerivedTextJoinTests
{
    /// <summary>
    /// Every kind of derived input joins by its text through a hash table.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The number of joined rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should probe a hash table")]
    [InlineData("SELECT COUNT(*) FROM (SELECT s, COUNT(*) AS c FROM t GROUP BY s) a JOIN t b ON a.s = b.s", 40)]
    [InlineData("SELECT COUNT(*) FROM t b JOIN (SELECT s, COUNT(*) AS c FROM t GROUP BY s) a ON a.s = b.s", 40)]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM t WHERE id < 5) a LEFT JOIN t b ON a.s = b.s", 16)]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM t WHERE id < 5) a RIGHT JOIN t b ON a.s = b.s", 40)]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM t WHERE id < 5) a FULL JOIN t b ON a.s = b.s", 40)]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM t WHERE id < 5) a FULL JOIN t b USING (s)", 40)]
    [InlineData("WITH a AS (SELECT s FROM t WHERE id < 5) SELECT COUNT(*) FROM a JOIN t b ON a.s = b.s", 16)]
    [InlineData("SELECT COUNT(*) FROM names a JOIN t b ON a.s = b.s", 16)]
    [InlineData("SELECT COUNT(*) FROM (VALUES ('n1'), ('n2'), (NULL), ('none'), ('')) AS a(s) JOIN t b ON a.s = b.s", 8)]
    [InlineData("SELECT COUNT(*) FROM t b JOIN UNNEST(ARRAY['n1', 'n2', NULL, 'none']) AS a(s) ON a.s = b.s", 8)]
    [InlineData("SELECT COUNT(*) FROM t b JOIN REGEXP_SPLIT_TO_TABLE('n1,n2,none', ',') AS a(s) ON a.s = b.s", 8)]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM t WHERE id < 0) b FULL JOIN REGEXP_SPLIT_TO_TABLE('n1,n2,none', ',') AS a(s) ON a.s = b.s", 3)]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM t WHERE id < 5) a JOIN (SELECT s, id FROM t) b ON a.s = b.s AND b.id > 9", 12)]
    [InlineData("SELECT COUNT(*) FROM (SELECT k FROM t WHERE id < 5) a JOIN t b ON a.k = b.k", 16)]
    [InlineData("SELECT COUNT(*) FROM (SELECT k FROM t WHERE id < 5) a JOIN t b ON a.k = b.s", 16)]
    [InlineData("SELECT COUNT(*) FROM (SELECT ARRAY[s] AS a FROM t WHERE id < 5) a JOIN (SELECT ARRAY[s] AS a FROM t) b ON a.a = b.a", 16)]
    public async Task Join_DerivedText_ShouldUseHash(string sql, long expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-text", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe([$"{expected}"]);
        session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths.ShouldBe(["join-hash"]);
        session.LastStatementMetrics.JoinCandidatePairs.ShouldBeLessThanOrEqualTo(40);
    }

    /// <summary>
    /// Null, empty, equal and padded texts match as the comparison of the two columns says.
    /// </summary>
    /// <param name="condition">The join condition.</param>
    /// <param name="expected">The joined rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text FULL JOIN: Should keep both sides and follow the collation")]
    [InlineData("a.s = b.s", "1|1 2|3 3| 4| 5|5 6|5 |2 |4")]
    [InlineData("a.s = b.s COLLATE case_insensitive", "1|1 1|2 2|3 3| 4|5 5|5 6|5 |4")]
    [InlineData("a.s = b.k", "1|1 2|3 3| 4| 5|5 6|5 |2 |4")]
    [InlineData("CAST(a.s AS CHAR(3)) = b.k", "1|1 2|3 3| 4| 5|5 6|5 |2 |4")]
    [InlineData("a.s = b.s AND a.i < b.i", "1| 2|3 3| 4| 5| 6| |1 |2 |4 |5")]
    public async Task FullJoin_DerivedText_ShouldMatchComparison(string condition, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-full", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE b (i INT PRIMARY KEY, s TEXT, k CHAR(3))");
        await session.ExecuteAsync("INSERT INTO b VALUES (1, 'a', 'a'), (2, 'A', 'A'), (3, '', ''), (4, NULL, NULL), (5, 'b', 'b')");

        // Act
        var rows = await RowsAsync(session, "SELECT a.i, b.i FROM (VALUES (1, 'a'), (2, ''), (3, NULL), (4, 'B'), (5, 'b'), (6, 'b')) AS a(i, s) "
            + $"FULL JOIN b ON {condition} ORDER BY a.i NULLS LAST, b.i NULLS LAST");

        // Assert
        string.Join(" ", rows).ShouldBe(expected);
    }

    /// <summary>
    /// A half surrogate pair fails only in a statement that compares it, as in a nested loop.
    /// </summary>
    /// <param name="source">The derived input with the value.</param>
    /// <param name="kind">The join.</param>
    /// <param name="unmatched">The rows of the join when its other input is empty.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should fail only where it compares half of a surrogate pair")]
    [InlineData("(VALUES (@p), ('n1'), (''), ('x'), ('y')) AS a(s)", "JOIN", 0)]
    [InlineData("(VALUES (@p), ('n1'), (''), ('x'), ('y')) AS a(s)", "LEFT JOIN", 5)]
    [InlineData("(VALUES (@p), ('n1'), (''), ('x'), ('y')) AS a(s)", "RIGHT JOIN", 0)]
    [InlineData("(SELECT @p || 'x' AS s FROM t) AS a", "JOIN", 0)]
    [InlineData("(SELECT CAST(@p AS CHAR(3)) AS s FROM t) AS a", "JOIN", 0)]
    [InlineData("(SELECT ARRAY[@p] AS s FROM t) AS a", "JOIN", 0)]
    [InlineData("UNNEST(ARRAY['n1', @p]) AS a(s)", "JOIN", 0)]
    [InlineData("REGEXP_SPLIT_TO_TABLE(@p || ',n1', ',') AS a(s)", "JOIN", 0)]
    public async Task Join_HalfSurrogatePair_ShouldFailWhereItIsCompared(string source, string kind, long unmatched)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-half", new());
        await using var session = await SeedAsync(engine);
        var parameters = new Dictionary<string, object?> { ["p"] = "n2", ["from"] = 0 };
        string column = source.Contains("ARRAY[@p] AS s", StringComparison.Ordinal) ? "ARRAY[s] AS s" : "s";
        string sql = $"SELECT COUNT(*) FROM {source} {kind} (SELECT {column} FROM t WHERE id > @from) b ON a.s = b.s";

        // Act: valid text, then no pair that reaches the comparison, then every pair.
        _ = await RowsAsync(session, sql, parameters);
        var valid = session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths;
        parameters["p"] = "\ud800";
        parameters["from"] = 100;
        var rows = await RowsAsync(session, sql, parameters);
        var invalid = session.LastStatementMetrics.JoinAccessPaths;
        parameters["from"] = 0;
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql, parameters));

        // Assert
        valid.ShouldBe(["join-hash"]);
        invalid.ShouldBe(["join-scan"]);
        rows.ShouldBe([$"{unmatched}"]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
        failure.InnerException.ShouldBeOfType<DatabaseTypeException>();
    }

    /// <summary>
    /// The text inside a key expression is checked too: the comparison with NULL reads no text.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should compare half of a surrogate pair with NULL")]
    public async Task Join_HalfSurrogatePairInExpression_ShouldCompareWithNull()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-half-key", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT COUNT(*), COUNT(a.s) FROM (SELECT NULLIF(s, s) AS s FROM t) b "
            + "LEFT JOIN (SELECT @p AS s FROM t WHERE id + 0 = 1) a ON UPPER(a.s) = b.s";

        // Act
        var valid = await RowsAsync(session, sql, new Dictionary<string, object?> { ["p"] = "n1" });
        var validPaths = session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths;
        var invalid = await RowsAsync(session, sql, new Dictionary<string, object?> { ["p"] = "\ud800" });
        var invalidPaths = session.LastStatementMetrics.JoinAccessPaths;

        // Assert
        valid.ShouldBe(["40|0"]);
        validPaths.ShouldBe(["join-hash"]);
        invalid.ShouldBe(["40|0"]);
        invalidPaths.ShouldBe(["join-scan"]);
    }

    /// <summary>
    /// FULL JOIN has no other algorithm, so its hash reports the value.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Derived text FULL JOIN: Should report half of a surrogate pair as its comparison does")]
    public async Task FullJoin_HalfSurrogatePair_ShouldFail()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-full-half", new());
        await using var session = await SeedAsync(engine);
        var parameters = new Dictionary<string, object?> { ["p"] = "\ud800" };

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session,
            "SELECT COUNT(*) FROM (VALUES (@p)) AS a(s) FULL JOIN t b ON a.s = b.s", parameters));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
    }

    /// <summary>
    /// Text of a function that streams its rows from a document or from an outer row stays unchecked.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The number of joined rows.</param>
    /// <param name="paths">The access paths.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should keep the nested loop for text it cannot check first")]
    [InlineData("SELECT COUNT(*) FROM t b JOIN JSON_TABLE('[\"n1\",\"n2\"]', '$[*]' COLUMNS (s TEXT PATH '$')) AS a ON a.s = b.s", 8, "join-scan")]
    [InlineData("SELECT COUNT(*) FROM (SELECT s FROM JSON_TABLE('[\"n1\",\"n2\"]', '$[*]' COLUMNS (s TEXT PATH '$')) AS j) a JOIN t b ON a.s = b.s", 8, "join-hash")]
    [InlineData("SELECT COUNT(*) FROM t c, LATERAL (SELECT c.s AS s) a JOIN t b ON a.s = b.s", 160, "lateral-loop|join-scan")]
    public async Task Join_UncheckedText_ShouldKeepNestedLoop(string sql, long expected, string paths)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-stream", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await RowsAsync(session, sql);
        var actual = session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths;
        var plan = await RowsAsync(session, "EXPLAIN " + sql);

        // Assert
        rows.ShouldBe([$"{expected}"]);
        actual.ShouldBe(paths.Split('|'));
        plan.Exists(row => row.Contains("HashJoin", StringComparison.Ordinal)).ShouldBe(paths == "join-hash");
    }

    /// <summary>
    /// A restriction on derived text removes its rows before the join pairs them.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Derived text restriction: Should filter the input when its text is valid")]
    public async Task Where_DerivedText_ShouldFilterInputBeforePairs()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-filter", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT COUNT(*) FROM (SELECT id, s FROM t UNION ALL SELECT 100, @p) a JOIN t b ON a.id < b.id WHERE a.s = 'n1' AND a.id > 1";
        var parameters = new Dictionary<string, object?> { ["p"] = "x" };

        // Act
        var filtered = await RowsAsync(session, sql, parameters);
        long pairs = session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs;
        parameters["p"] = "\ud800";
        var unfiltered = await RowsAsync(session, sql, parameters);
        long allPairs = session.LastStatementMetrics.JoinCandidatePairs;

        // Assert: rows 11, 21 and 31 of 40 match, and the row with the invalid text pairs with nothing.
        filtered.ShouldBe(["57"]);
        unfiltered.ShouldBe(["57"]);
        pairs.ShouldBe(3 * 40);
        allPairs.ShouldBe(40 * 40);
    }

    /// <summary>
    /// MERGE and joined UPDATE and DELETE statements find their source by its text.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Derived text source: Should drive MERGE, UPDATE and DELETE")]
    public async Task Dml_DerivedTextSource_ShouldMatchByText()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-dml", new());
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (s TEXT PRIMARY KEY, n INT)");
        await session.ExecuteAsync("CREATE TABLE u (s TEXT, n INT)");
        await session.ExecuteAsync("INSERT INTO t VALUES ('a', 1), ('b', 2), ('c', 3), ('d', 4)");
        await session.ExecuteAsync("INSERT INTO u VALUES ('a', 1), ('e', 5)");

        // Act
        await session.ExecuteAsync("MERGE INTO t USING (SELECT s, n * 10 AS n FROM u) AS v ON t.s = v.s WHEN MATCHED THEN UPDATE SET n = v.n "
            + "WHEN NOT MATCHED THEN INSERT VALUES (v.s, v.n) WHEN NOT MATCHED BY SOURCE AND t.s = 'd' THEN DELETE");
        await session.ExecuteAsync("UPDATE t SET n = v.n FROM (SELECT 'b' AS s, 20 AS n UNION ALL SELECT 'x', 0) AS v WHERE t.s = v.s");
        await session.ExecuteAsync("DELETE FROM t USING (SELECT 'c' AS s UNION ALL SELECT 'x') AS v WHERE t.s = v.s");
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "UPDATE t SET n = 0 FROM (SELECT CAST(@p AS TEXT) AS s) AS v WHERE t.s = v.s", new Dictionary<string, object?> { ["p"] = "\udc00" }));

        // Assert
        (await RowsAsync(session, "SELECT s, n FROM t ORDER BY s")).ShouldBe(["a|10", "b|20", "e|50"]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
    }

    /// <summary>
    /// A derived input in temporary files is checked there.
    /// </summary>
    /// <param name="valid">Whether the last text is valid.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should check an input that spilled")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Join_SpilledDerivedText_ShouldCheckEveryRow(bool valid)
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "derived-text-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("derived-spill");
            builder.Options.TempDirectory = root;
            builder.Options.StatementMemoryBudget = 262144;
            await using var engine = await builder.BuildAsync();
            await using var session = await SeedAsync(engine, 4000);
            var parameters = new Dictionary<string, object?> { ["p"] = valid ? "zz" : "z\ud800" };

            // Act
            var rows = await RowsAsync(session, "SELECT COUNT(*) FROM (SELECT CASE id WHEN 4000 THEN @p ELSE s END AS s, id FROM t ORDER BY id) a "
                + "JOIN (SELECT s FROM t WHERE id + 0 < 0) b ON a.s = b.s", parameters);

            // Assert
            rows.ShouldBe(["0"]);
            session.LastStatementMetrics.ShouldNotBeNull().Spill.ShouldNotBeNull();
            session.LastStatementMetrics.JoinAccessPaths.ShouldBe([valid ? "join-hash" : "join-scan"]);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    /// <summary>
    /// EXPLAIN ANALYZE counts the pairs of the loop that replaced the planned hash join.
    /// </summary>
    /// <param name="grouped">Whether the join is part of a grouped tree.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should count the compared pairs in EXPLAIN ANALYZE")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplainAnalyze_HalfSurrogatePair_ShouldCountPairs(bool grouped)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-analyze", new());
        await using var session = await SeedAsync(engine);
        string sql = "EXPLAIN ANALYZE SELECT COUNT(*) FROM (SELECT id, CASE id WHEN 40 THEN @p ELSE 'n1' END AS s FROM t) a "
            + (grouped ? "RIGHT JOIN" : "JOIN") + " t b ON a.id < b.id AND a.s = b.s";

        // Act
        var valid = await RowsAsync(session, sql, new Dictionary<string, object?> { ["p"] = "x" });
        var invalid = await RowsAsync(session, sql, new Dictionary<string, object?> { ["p"] = "\ud800" });

        // Assert
        Step(valid).ShouldContain("HashJoin");
        Step(valid).ShouldEndWith($"|{39 * 4}");
        Step(valid).ShouldContain("hash_status=fitting");
        Step(invalid).ShouldEndWith($"|{40 * 40}");
        Step(invalid).ShouldContain("hash_status=not_used");

        static string Step(List<string> plan) => plan.Single(row => row.Contains("JoinStep", StringComparison.Ordinal));
    }

    /// <summary>
    /// A key that can fail is evaluated only for a row that has a partner to compare with, as in a nested loop.
    /// </summary>
    /// <param name="source">The joined inputs with their condition.</param>
    /// <param name="expected">The number of joined rows.</param>
    /// <param name="code">The error code once there is a row to compare.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should not evaluate a failing key without a row to compare")]
    [InlineData("(SELECT s FROM t) a JOIN none b ON CAST(a.s AS INT) = b.id", 0)]
    [InlineData("(SELECT s FROM t) a LEFT JOIN none b ON CAST(a.s AS INT) = b.id", 40)]
    [InlineData("none b JOIN (SELECT s FROM t) a ON CAST(a.s AS INT) = b.id", 0)]
    [InlineData("none b RIGHT JOIN (SELECT s FROM t) a ON CAST(a.s AS INT) = b.id", 40)]
    [InlineData("t a JOIN none b ON CAST(a.k AS INT) = b.id", 0)]
    [InlineData("t a LEFT JOIN none b ON CAST(a.k AS INT) = b.id", 40)]
    [InlineData("t a LEFT JOIN none b ON CAST(a.s AS INT) = b.id", 40)]
    [InlineData("none b JOIN REGEXP_SPLIT_TO_TABLE('n1,n2,n3,n4,n5', ',') AS a(s) ON CAST(a.s AS INT) = b.id", 0)]
    [InlineData("none b LEFT JOIN REGEXP_SPLIT_TO_TABLE('n1,n2,n3,n4,n5', ',') AS a(s) ON CAST(a.s AS INT) = b.id", 0)]
    [InlineData("none b LEFT JOIN GENERATE_SERIES(1, 3) AS a(i) ON 1 / (a.i - 1) = b.id", 0, "CS02001")]
    [InlineData("none b RIGHT JOIN REGEXP_SPLIT_TO_TABLE('n1,n2,n3,n4,n5', ',') AS a(s) ON CAST(a.s AS INT) = b.id", 5)]
    public async Task Join_FailingKey_ShouldNotEvaluateItWithoutPair(string source, long expected, string code = "CS02022")
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-failing", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE none (id INT PRIMARY KEY)");

        // Act
        var rows = await RowsAsync(session, $"SELECT COUNT(*) FROM {source}");
        await session.ExecuteAsync("INSERT INTO none VALUES (1)");
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, $"SELECT COUNT(*) FROM {source}"));

        // Assert
        rows.ShouldBe([$"{expected}"]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    /// <summary>
    /// Where a hash cannot spill, a join whose hash exceeds the budget runs as a nested loop.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The number of rows.</param>
    /// <param name="path">The access path.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should run as a loop when its hash exceeds the budget")]
    [InlineData("SELECT DISTINCT a.s FROM (SELECT s FROM t WHERE id < 5) a LEFT JOIN big b ON a.s = b.s", 4, "join-scan")]
    [InlineData("SELECT DISTINCT a.id FROM t a LEFT JOIN big b ON a.k = b.k", 40, "join-scan")]
    [InlineData("SELECT a.id FROM t a LEFT JOIN UNNEST(@list) b(s) ON a.s = b.s", 40, "join-hash")]
    [InlineData("SELECT a.id FROM UNNEST(@list) b(s) RIGHT JOIN t a ON a.s = b.s", 40, "join-scan")]
    [InlineData("SELECT a.id FROM (SELECT id, s FROM t) a LEFT JOIN big b ON a.s = b.s", 40, "join-hash")]
    [InlineData("SELECT a.id FROM t a LEFT JOIN big b ON a.k = b.k", 40, "join-hash")]
    public async Task Join_HashAboveBudget_ShouldCompareOrSpill(string sql, int expected, string path)
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "derived-budget-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("derived-budget");
            builder.Options.TempDirectory = root;
            builder.Options.StatementMemoryBudget = 262144;
            await using var engine = await builder.BuildAsync();
            await using var session = await SeedAsync(engine);
            await session.ExecuteAsync("CREATE TABLE big (id INT PRIMARY KEY, s TEXT, k CHAR(6))");
            for (int first = 1; first <= 6000; first += 1000)
            { await session.ExecuteAsync($"INSERT INTO big SELECT v, 'm' || v, 'm' || v FROM GENERATE_SERIES({first}, {first + 999}) AS g(v)"); }
            await session.ExecuteAsync("UPDATE big SET s = 'n1', k = 'n1' WHERE id = 6000");
            var parameters = new Dictionary<string, object?> { ["list"] = Enumerable.Range(1, 5000).Select(i => $"{(i == 5000 ? "n" : "m")}{i % 4999}").ToArray() };

            // Act
            var rows = await RowsAsync(session, sql, parameters);

            // Assert
            rows.Count.ShouldBe(expected);
            session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths.ShouldBe([path]);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    /// <summary>
    /// Invalid text in one input runs the joins on derived text as nested loops and leaves the other hashes alone.
    /// </summary>
    /// <param name="valid">Whether the third input holds valid text.</param>
    /// <param name="many">Whether both text inputs are large enough to hash.</param>
    /// <param name="paths">The access paths.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should compare the text of every derived input when one holds invalid text")]
    [InlineData(true, true, "join-hash|join-hash|join-hash")]
    [InlineData(false, true, "join-scan|join-hash|join-scan")]
    [InlineData(true, false, "join-scan|join-hash|join-scan")]
    [InlineData(false, false, "join-scan|join-hash|join-scan")]
    public async Task Join_TwoDerivedInputs_ShouldCompareTextWhenOneIsInvalid(bool valid, bool many, string paths)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-two", new());
        await using var session = await SeedAsync(engine);
        // With empty and singleton inputs loops are cheaper, even with valid text.
        string a = many ? "SELECT id, CASE WHEN id>40 THEN s END AS s FROM t" : "SELECT id, s FROM t WHERE id > 40";
        string c = many ? "SELECT @p AS s FROM t" : "SELECT @p AS s";
        string sql = $"SELECT COUNT(*) FROM ({a}) a RIGHT JOIN (SELECT id, s FROM t) b ON a.s = b.s "
            + $"LEFT JOIN (SELECT id AS i FROM t) d ON d.i = b.id LEFT JOIN ({c}) c ON c.s = a.s AND a.id > 0";

        // Act
        var rows = await RowsAsync(session, sql, new Dictionary<string, object?> { ["p"] = valid ? "n1" : "\ud800" });

        // Assert
        rows.ShouldBe(["40"]);
        session.LastStatementMetrics.ShouldNotBeNull().JoinAccessPaths.ShouldBe(paths.Split('|'));
    }

    /// <summary>
    /// Each run of a correlated subquery checks the text of its own derived rows.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [SqlEngine] - Derived text join: Should check the text in every run of a correlated subquery")]
    public async Task Join_CorrelatedDerivedText_ShouldCheckEveryRun()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-correlated", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT o.id, (SELECT COUNT(*) FROM (SELECT CASE o.id WHEN 2 THEN @p ELSE s END AS s FROM t WHERE id < 9) a "
            + "JOIN (SELECT s FROM t WHERE o.id <> @from) b ON a.s = b.s) AS n FROM t o WHERE o.id < 4 ORDER BY o.id";
        var parameters = new Dictionary<string, object?> { ["p"] = "\ud800", ["from"] = 2 };

        // Act: the second run holds the invalid text, first without and then with rows to compare.
        var rows = await RowsAsync(session, sql, parameters);
        parameters["from"] = 0;
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, sql, parameters));

        // Assert
        rows.ShouldBe(["1|32", "2|0", "3|32"]);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
    }

    /// <summary>
    /// Every kind of text restriction filters a derived input, and one of an outer join keeps its unmatched rows.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The number of joined rows.</param>
    /// <param name="pairs">The most pairs that the join compares.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text restriction: Should filter by every text condition")]
    [InlineData("SELECT COUNT(*) FROM (SELECT id, s FROM t) a JOIN t b ON a.id < b.id WHERE a.s LIKE 'n1%' AND a.id > 1", 57, 120)]
    [InlineData("SELECT COUNT(*) FROM (SELECT id, s FROM t) a JOIN t b ON a.id < b.id WHERE a.s BETWEEN 'n1' AND 'n1z' AND a.id > 1", 57, 120)]
    [InlineData("SELECT COUNT(*) FROM (SELECT id, s FROM t) a JOIN t b ON a.id < b.id WHERE a.s IN ('n1', 'other') AND a.id > 1", 57, 120)]
    [InlineData("SELECT COUNT(*) FROM t b LEFT JOIN (SELECT id, s FROM t) a ON a.id < b.id AND a.s = 'n1' AND a.id > 1", 68, 120)]
    [InlineData("SELECT COUNT(*) FROM t b LEFT JOIN (SELECT id, s FROM t) a ON a.id < b.id AND a.s = 'none'", 40, 0)]
    public async Task Where_DerivedTextCondition_ShouldFilterInput(string sql, long expected, long pairs)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-conditions", new());
        await using var session = await SeedAsync(engine);

        // Act
        var rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe([$"{expected}"]);
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBeLessThanOrEqualTo(pairs);
    }

    /// <summary>
    /// FULL JOIN hashes every row of its right input, and compares a left row only with those.
    /// </summary>
    /// <param name="source">The joined inputs.</param>
    /// <param name="expected">The joined rows, or null when the statement fails.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [SqlEngine] - Derived text FULL JOIN: Should report invalid text of its right input without a left row")]
    [InlineData("(SELECT @p AS s) a FULL JOIN (SELECT s FROM t WHERE id < 0) b", "1")]
    [InlineData("(SELECT s FROM t WHERE id < 0) b FULL JOIN (SELECT @p AS s) a", null)]
    public async Task FullJoin_InvalidTextWithoutPair_ShouldFailOnTheRight(string source, string? expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("derived-full-side", new());
        await using var session = await SeedAsync(engine);
        var parameters = new Dictionary<string, object?> { ["p"] = "\ud800" };
        string sql = $"SELECT COUNT(*) FROM {source} ON a.s = b.s";

        // Act
        List<string>? rows = null;
        DatabaseException? failure = null;
        try { rows = await RowsAsync(session, sql, parameters); }
        catch (DatabaseException error) { failure = error; }

        // Assert
        rows?.ShouldHaveSingleItem().ShouldBe(expected);
        failure?.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
        (failure is null).ShouldBe(expected is not null);
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine, int count = 40)
    {
        var database = await engine.CreateDatabaseAsync("db");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, s TEXT, k CHAR(6))");
        for (int first = 1; first <= count; first += 1000)
        {
            var sql = new StringBuilder("INSERT INTO t VALUES ");
            for (int id = first; id < first + 1000 && id <= count; id++)
            { sql.Append(id == first ? "" : ",").Append(CultureInfo.InvariantCulture, $"({id}, 'n{id % 10}', 'n{id % 10}')"); }
            await session.ExecuteAsync(sql.ToString());
        }
        await session.ExecuteAsync("CREATE VIEW names AS SELECT s FROM t WHERE id < 5");
        return session;
    }

    private static async Task<List<string>> RowsAsync(SqlDatabaseSession session, string sql, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var result = (await session.ExecuteAsync(sql, parameters)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync()) { rows.Add(string.Join("|", Enumerable.Range(0, row.FieldCount).Select(row.GetValue))); }
        return rows;
    }
}
