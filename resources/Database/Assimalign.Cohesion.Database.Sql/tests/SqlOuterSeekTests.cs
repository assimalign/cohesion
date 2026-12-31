using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Reads the table of a subquery by a key: a value of an enclosing row, or a constant where the subquery is
/// planned before anything runs. The expected rows are those of PostgreSQL 16.
/// </summary>
public sealed class SqlOuterSeekTests
{
    private const string recursion = "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) ";

    /// <summary>
    /// Reads a table inside a subquery through an index.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="seek">The index and the bounds that EXPLAIN shows.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should read the table of a subquery by its key")]
    [InlineData("SELECT o.id, (SELECT i.n FROM item i WHERE i.id = o.id) FROM ord o WHERE o.id < 4", "item_id|id = outer.id", "1,1;2,2;3,3")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.id) FROM ord o WHERE o.id < 4", "item_ord|ord = outer.id", "1,10;2,10;3,10")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.ord = o.id AND i.n = 3)", "item_ord|ord = outer.id", "3")]
    [InlineData("SELECT o.id FROM ord o WHERE NOT EXISTS (SELECT 1 FROM item i WHERE o.id = i.ord)", "item_ord|ord = outer.id", "31;32")]
    [InlineData("SELECT o.id FROM ord o WHERE 1 IN (SELECT i.n FROM item i WHERE i.ord = o.id)", "item_ord|ord = outer.id", "1")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id <= ANY (SELECT i.id FROM item i WHERE i.id = o.id - 29)", "item_id|id = (expression)", "")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id > ANY (SELECT i.id FROM item i WHERE i.id = o.id - 29)", "item_id|id = (expression)", "30;31;32")]
    [InlineData("SELECT o.id, (SELECT MIN(i.id) FROM item i WHERE i.name = o.name) FROM ord o WHERE o.id < 3", "item_name|name = outer.name", "1,1;2,2")]
    [InlineData("SELECT o.id, (SELECT MIN(i.id) FROM item i WHERE i.ci = o.name) FROM ord o WHERE o.id < 3", "item_ci|ci = outer.name", "1,1;2,2")]
    [InlineData("SELECT o.id, (SELECT MIN(i.id) FROM item i WHERE i.code = o.code) FROM ord o WHERE o.id < 3", "item_code|code = outer.code", "1,1;2,2")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.id AND i.id = o.id) FROM ord o WHERE o.id < 3", "item_id|id = outer.id", "1,1;2,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.n = o.id AND i.kind = 1) FROM ord o WHERE o.id < 3", "item_kind_n|kind = 1 AND n = outer.id", "1,5;2,0")]
    [InlineData("SELECT o.id, (SELECT MAX(i.id) FROM item i WHERE i.n = o.id AND i.kind = o.kind) FROM ord o WHERE o.id < 3", "item_kind_n|kind = outer.kind AND n = outer.id", "1,271;2,272")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.n = o.id AND i.kind = o.kind AND i.id = o.id) FROM ord o WHERE o.id < 4", "item_id|id = outer.id", "1,0;2,1;3,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.id = o.id AND i.id = o.kind) FROM ord o WHERE o.id < 4", "item_id|id = outer.id", "1,1;2,0;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.id AND i.n = o.id AND i.kind = o.kind) FROM ord o WHERE o.id < 3", "item_kind_n|kind = outer.kind AND n = outer.id", "1,5;2,10")]
    [InlineData("SELECT o.id, (SELECT i.id FROM item i WHERE i.ord = o.id ORDER BY i.id DESC LIMIT 1) FROM ord o WHERE o.id < 3", "item_ord|ord = outer.id", "1,271;2,272")]
    [InlineData("SELECT o.id, (SELECT SUM(i.id) FROM item i WHERE i.ord = o.id GROUP BY i.ord) FROM ord o WHERE o.id < 3", "item_ord|ord = outer.id", "1,1360;2,1370")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM (SELECT i.kind FROM item i WHERE i.ord = o.id GROUP BY ROLLUP (i.kind)) g) FROM ord o WHERE o.id < 3", "item_ord|ord = outer.id", "1,3;2,2")]
    [InlineData("SELECT o.id, (SELECT MAX(w.r) FROM (SELECT ROW_NUMBER() OVER (ORDER BY i.id) AS r FROM item i WHERE i.ord = o.id) w) FROM ord o WHERE o.id < 3", "item_ord|ord = outer.id", "1,10;2,10")]
    [InlineData("SELECT o.id, l.id FROM ord o JOIN LATERAL (SELECT i.id FROM item i WHERE i.ord = o.id ORDER BY i.id LIMIT 2) l ON TRUE WHERE o.id < 3 ORDER BY 1, 2", "item_ord|ord = outer.id", "1,1;1,31;2,2;2,32")]
    [InlineData("SELECT o.id, (SELECT (SELECT COUNT(*) FROM item i WHERE i.ord = p.id AND i.n = o.id) FROM ord p WHERE p.id = o.id) FROM ord o WHERE o.id < 3", "item_ord|ord = outer.id", "1,10;2,10")]
    [InlineData("SELECT (SELECT COUNT(*) FROM item i WHERE i.ord = q.k) FROM (SELECT o.id AS k FROM ord o WHERE o.id < 3) q", "item_ord|ord = outer.k", "10;10")]
    [InlineData("SELECT o.kind, (SELECT COUNT(*) FROM item i WHERE i.ord = o.kind) FROM ord o WHERE o.kind = 1 GROUP BY o.kind", "item_ord|ord = outer.kind", "1,10")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id < 4 ORDER BY (SELECT -i.n FROM item i WHERE i.id = o.id)", "item_id|id = outer.id", "3;2;1")]
    [InlineData(recursion + "SELECT r.n, (SELECT COUNT(*) FROM item i WHERE i.ord = r.n) FROM r", "item_ord|ord = outer.n", "1,10;2,10;3,10")]
    [InlineData(recursion + "SELECT r.n, (SELECT i.n FROM item i WHERE i.id = 42) FROM r", "item_id|id = 42", "1,12;2,12;3,12")]
    [InlineData(recursion + "SELECT r.n, i.n FROM r, item i WHERE i.id = 42", "item_id|id = 42", "1,12;2,12;3,12")]
    [InlineData(recursion + "SELECT i.n FROM item i WHERE i.id = 42 AND EXISTS (SELECT 1 FROM r)", "item_id|id = 42", "12")]
    [InlineData("SELECT o.id, (SELECT SUM(i.id) FROM item i JOIN ord p ON p.id = i.ord WHERE i.ord = o.id) FROM ord o WHERE o.id < 3", "item_ord|ord = outer.id", "1,1360;2,1370")]
    [InlineData("SELECT o.id, (SELECT SUM(i.id) FROM ord p JOIN item i ON p.id = i.ord WHERE i.id = o.id) FROM ord o WHERE o.id < 3", "item_id|id = outer.id", "1,1;2,2")]
    [InlineData("SELECT o.id, (SELECT COUNT(i.id) FROM ord p LEFT JOIN item i ON p.id = i.n AND i.id = o.id WHERE p.id = 1) FROM ord o WHERE o.id < 3", "item_id|id = outer.id", "1,1;2,0")]
    public async Task Execute_SubqueryWithKey_ShouldSeek(string sql, string seek, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldContain(seek);
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Assigns, inserts and merges the value of a subquery that has a key.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="seek">The index and the bounds that EXPLAIN shows.</param>
    /// <param name="expected">The changed rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should read the table of a written value by its key")]
    [InlineData("INSERT INTO target VALUES (9, (SELECT i.n FROM item i WHERE i.id = 42)) RETURNING id, v", "item_id|id = 42", "9,12")]
    [InlineData("INSERT INTO target VALUES (9, (SELECT i.n FROM item i WHERE i.id = CAST('42' AS INT) + 1)) RETURNING id, v", "item_id|id = 43", "9,13")]
    [InlineData("INSERT INTO target VALUES (9, (SELECT COUNT(*) FROM item i WHERE i.id BETWEEN 5 AND 8)) RETURNING id, v", "item_id|id >= 5 AND id <= 8", "9,4")]
    [InlineData("INSERT INTO target VALUES (9, (SELECT COUNT(*) FROM ord o JOIN item i ON i.ord = o.id WHERE o.id = 4)) RETURNING id, v", "ord_id|id = 4", "9,10")]
    [InlineData("INSERT INTO target SELECT o.id + 10, (SELECT i.n FROM item i WHERE i.id = o.id) FROM ord o WHERE o.id < 3 RETURNING id, v", "item_id|id = outer.id", "11,1;12,2")]
    [InlineData("UPDATE target SET v = (SELECT i.n FROM item i WHERE i.id = target.id) RETURNING id, v", "item_id|id = outer.id", "1,1;2,2;3,3")]
    [InlineData("UPDATE target SET v = (SELECT COUNT(*) FROM item i WHERE i.ord = target.id AND i.kind = 0) RETURNING id, v", "item_ord|ord = outer.id", "1,5;2,10;3,5")]
    [InlineData("UPDATE target SET v = (SELECT SUM(i.id) FROM item i JOIN ord o ON o.id = i.ord WHERE o.id = target.id) RETURNING id, v", "ord_id|id = outer.id", "1,1360;2,1370;3,1380")]
    [InlineData("UPDATE target SET v = 7 WHERE EXISTS (SELECT 1 FROM item i WHERE i.ord = target.id AND i.id = 32) RETURNING id, v", "item_id|id = 32", "2,7")]
    [InlineData("DELETE FROM target WHERE (SELECT i.n FROM item i WHERE i.id = target.id) > 1 RETURNING id, v", "item_id|id = outer.id", "2,0;3,0")]
    [InlineData("MERGE INTO target USING ord ON target.id = ord.id WHEN MATCHED AND ord.id < 3 THEN UPDATE SET v = (SELECT i.n FROM item i WHERE i.id = ord.id + 30) " +
        "WHEN NOT MATCHED AND ord.id = 4 THEN INSERT VALUES (ord.id, (SELECT i.n FROM item i WHERE i.id = 42)) RETURNING target.id, target.v", "item_id|id = 42", "1,1;2,2;4,12")]
    public async Task Write_SubqueryWithKey_ShouldSeek(string sql, string seek, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldContain(seek);
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Leaves an index alone that does not hold exactly the rows the equality accepts.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should scan where no index answers the comparison")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.free = o.id) FROM ord o WHERE o.id < 3", "1,10;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.part = o.id) FROM ord o WHERE o.id IN (1, 6)", "1,10;6,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.name = o.name COLLATE case_insensitive) FROM ord o WHERE o.id < 3", "1,1;2,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.name = o.code) FROM ord o WHERE o.id < 3", "1,1;2,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.code = o.name) FROM ord o WHERE o.id < 3", "1,1;2,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = CAST(o.id AS DOUBLE PRECISION)) FROM ord o WHERE o.id < 3", "1,10;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord > o.id AND i.id < 31) FROM ord o WHERE o.id IN (1, 6)", "1,29;6,24")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.id OR i.id = o.id) FROM ord o WHERE o.id < 3", "1,10;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord + 0 = o.id) FROM ord o WHERE o.id < 3", "1,10;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = ABS(o.id)) FROM ord o WHERE o.id < 3", "1,10;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = i.n AND i.n < o.id) FROM ord o WHERE o.id < 3", "1,0;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM ord p LEFT JOIN item i ON p.id = i.ord WHERE p.id < 3 AND i.ord = o.id) FROM ord o WHERE o.id < 3", "1,10;2,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM ord p LEFT JOIN item i ON p.id = i.n AND p.id = o.id AND i.id < 31) FROM ord o WHERE o.id < 3", "1,32;2,32")]
    public async Task Execute_SubqueryWithoutKey_ShouldNotSeekByTheOuterRow(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldNotMatch(@"(?:IndexOnlyScan|IndexSeek)\|(?![^;]*; keeps_rows=)[^;]*(= outer\.|\(expression\))");
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Compares the indexed column with a value that it cannot hold.
    /// </summary>
    /// <param name="key">The compared value, over the rows of <c>odd</c>.</param>
    /// <param name="column">The compared column of <c>item</c>.</param>
    /// <param name="expected">The number of items per row of <c>odd</c>.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should count what the comparison counts")]
    [InlineData("o.d", "ord", "1,10;2,0;3,0;4,0;5,0")]
    [InlineData("o.b", "ord", "1,10;2,10;3,0;4,0;5,0")]
    [InlineData("o.b", "wide", "1,10;2,10;3,1;4,0;5,0")]
    [InlineData("-o.b", "ord", "1,0;2,0;3,0;4,10;5,0")]
    [InlineData("o.b * 2", "ord", "1,10;2,10;3,0;4,0;5,0")]
    [InlineData("CAST(o.d AS DECIMAL(10,2))", "ord", "1,10;2,0;3,0;4,0;5,0")]
    [InlineData("o.t", "name", "1,1;2,0;3,0;4,0;5,1")]
    [InlineData("o.t", "ci", "1,1;2,1;3,0;4,0;5,1")]
    [InlineData("o.t", "word", "1,1;2,0;3,0;4,0;5,0")]
    [InlineData("o.c", "code", "1,1;2,0;3,0;4,0;5,1")]
    [InlineData("CAST(o.t AS VARCHAR(2))", "name", "1,1;2,0;3,0;4,0;5,1")]
    public async Task Execute_KeyOutsideTheColumn_ShouldCountWhatTheComparisonCounts(string key, string column, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE odd (id INT PRIMARY KEY, d DECIMAL(10,1), b BIGINT, t TEXT, c CHAR(4))");
        await session.ExecuteAsync("INSERT INTO odd VALUES (1, 1.0, 1, 'n1', 'n1'), (2, 1.5, 2, 'N1', 'N1'), " +
            "(3, 99999999.0, 9000000000, 'none of them', 'none'), (4, NULL, -4, NULL, NULL), (5, -1.0, NULL, 'n2', 'n2')");

        // Act
        string sql = $"SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.{column} = {key}) FROM odd o ORDER BY o.id";
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        string operation = column == "ci" ? "IndexSeek" : "IndexOnlyScan";
        plan.ShouldContain($"{operation}|dbo.item|item_{column}|{column} = ");
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Fails only where a row reaches the comparison whose key fails.
    /// </summary>
    /// <param name="filter">The other condition of the subquery.</param>
    /// <param name="expected">The rows, or null for a failure.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should report a failing key only for a row that is compared with it")]
    [InlineData("i.ord = o.id + 9223372036854775807", null)]
    [InlineData("i.free < 0 AND i.ord = o.id + 9223372036854775807", "1,0;2,0")]
    [InlineData("i.id < 0 AND i.ord = o.id + 9223372036854775807", "1,0;2,0")]
    [InlineData("i.ord = CAST(o.name AS INT)", null)]
    [InlineData("i.id = 0 AND i.ord = CAST(o.name AS INT)", "1,0;2,0")]
    public async Task Execute_FailingKey_ShouldFailWithTheComparison(string filter, string? expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);
        string sql = $"SELECT o.id, (SELECT COUNT(*) FROM item i WHERE {filter}) FROM ord o WHERE o.id < 3";

        // Act
        Task<string> Act() => RowsAsync(session, sql);

        // Assert
        if (expected is null) { await Should.ThrowAsync<DatabaseException>(Act); }
        else { (await Act()).ShouldBe(expected); }
    }

    /// <summary>
    /// Compares half of a surrogate pair, which has no order and no equal, as the comparison does.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Outer seek: Should refuse a key that is half of a surrogate pair")]
    public async Task Execute_HalfSurrogatePair_ShouldFailWithTheComparison()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);
        var parameters = new Dictionary<string, object?> { ["p"] = "a\ud800" };
        const string source = "FROM (SELECT CAST(@p AS TEXT) AS s) o";

        // Act
        async Task Compare() => await session.ExecuteAsync($"SELECT (SELECT COUNT(*) FROM item i WHERE i.name = o.s) {source}", parameters);
        var none = (DatabaseResultSet)await session.ExecuteAsync($"SELECT (SELECT COUNT(*) FROM item i WHERE i.id <= 40 AND i.free < 0 AND i.name = o.s) {source}", parameters);
        long reads = session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined;

        // Assert
        await Should.ThrowAsync<DatabaseException>(Compare);
        (await ReadAsync(none, ',')).ShouldBe("0");
        reads.ShouldBeInRange(1, 41);
    }

    /// <summary>
    /// Reads only the rows of the key.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Outer seek: Should read only the rows of the key")]
    public async Task Execute_CorrelatedCount_ShouldReadTheRowsOfTheKey()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN ANALYZE SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.id) FROM ord o WHERE o.id < 4", '|');

        // Assert
        plan.ShouldContain("IndexOnlyScan|dbo.item|item_ord|ord = outer.id");
        plan.ShouldContain("ord = outer.id; index_entries_read=30; base_rows_fetched=0||30");
    }

    /// <summary>
    /// Reads only the rows of the key wherever the table stands: in a join, beside recursion, under NULL.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="reads">
    /// The rows that all tables give up at most. A scan of item adds 300. A subquery with another table than item keeps the 32 rows of ord in a
    /// hash from its second run on, so they are read twice.
    /// </param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should read few rows wherever the table of the key stands")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.k) FROM (SELECT id, NULLIF(id, 2) AS k FROM ord WHERE id < 4) o", 24, "1,10;2,0;3,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.id = 0 AND i.ord = CAST(o.name AS INT)) FROM ord o WHERE o.id < 4", 3, "1,0;2,0;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.id <= 40 AND i.free < 0 AND i.ord = CAST(o.name AS INT)) FROM ord o WHERE o.id < 4", 123, "1,0;2,0;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i JOIN ord p ON p.id = i.n WHERE i.ord = o.id) FROM ord o WHERE o.id < 4", 97, "1,10;2,10;3,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM ord p JOIN item i ON p.id = i.n WHERE i.ord = o.id) FROM ord o WHERE o.id < 4", 97, "1,10;2,10;3,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM ord p JOIN item i ON p.id = i.n WHERE i.id = o.id) FROM ord o WHERE o.id < 4", 9, "1,1;2,1;3,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i JOIN ord p ON p.id = i.n WHERE i.ord = o.id AND p.kind = o.kind)" +
        " FROM ord o WHERE o.id < 4", 97, "1,10;2,10;3,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM ord p JOIN item i ON p.id = i.n WHERE i.ord = o.id AND p.kind = o.kind)" +
        " FROM ord o WHERE o.id < 4", 97, "1,10;2,10;3,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i, ord p WHERE p.id = i.n AND i.ord = o.id AND p.kind = o.kind)" +
        " FROM ord o WHERE o.id < 4", 97, "1,10;2,10;3,10")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i JOIN ord p ON p.id = i.n WHERE p.id = o.id) FROM ord o WHERE o.id < 4", 906, "1,10;2,10;3,10")]
    [InlineData(recursion + "SELECT r.n, (SELECT COUNT(*) FROM item i WHERE i.ord = r.n) FROM r", 40, "1,10;2,10;3,10")]
    [InlineData(recursion + "SELECT r.n, (SELECT COUNT(*) FROM item i JOIN ord p ON p.id = i.n WHERE i.ord = r.n) FROM r", 70, "1,10;2,10;3,10")]
    // A recursion that is written first stays there: its 3 rows read the 10 items of each key.
    [InlineData(recursion + "SELECT o.id, (SELECT COUNT(*) FROM r JOIN item i ON i.n = r.n WHERE i.ord = o.id) FROM ord o WHERE o.id < 4", 93, "1,10;2,10;3,10")]
    [InlineData(recursion + "SELECT r.n, l.c FROM r, LATERAL (SELECT COUNT(*) AS c FROM item i WHERE i.ord = r.n) l", 40, "1,10;2,10;3,10")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT (SELECT i.id + 1 FROM item i WHERE i.id = r.n) FROM r WHERE r.n < 3) SELECT n FROM r", 8, "1;2;3")]
    public async Task Execute_SubqueryWithKey_ShouldReadFewRows(string sql, int reads, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBeLessThanOrEqualTo(reads);
    }

    /// <summary>
    /// Chooses between a constant and an outer key of the same length by the entries of the constant.
    /// </summary>
    /// <param name="kind">The compared constant.</param>
    /// <param name="seek">The index and the bounds that EXPLAIN shows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should prefer a constant with few rows and otherwise the outer key")]
    [InlineData(0, "item_ord|ord = outer.id")]
    [InlineData(1, "item_ord|ord = outer.id")]
    [InlineData(7, "item_kind|kind = 7")]
    public async Task Execute_ConstantAndOuterKey_ShouldChooseByCount(int kind, string seek)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("DROP INDEX item_kind_n ON item");
        await session.ExecuteAsync("CREATE INDEX item_kind ON item (kind)");
        await session.ExecuteAsync("INSERT INTO item (id, ord, n, kind) VALUES (900, 2, 0, 7), (901, 3, 0, 7)");
        string sql = $"SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.kind = {kind} AND i.ord = o.id)";

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldContain(seek);
        rows.Split(';').Length.ShouldBe(kind switch { 0 => 30, 1 => 15, _ => 2 });
    }

    /// <summary>
    /// Compares the size of the key of each run with the size of the range that the constants give.
    /// </summary>
    /// <param name="filter">The condition of the subquery on <c>many</c>, over the outer rows (1, 0), (2, 1) and (3, 2).</param>
    /// <param name="reads">The rows that all tables give up at most. A scan of <c>many</c> adds 2,000.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should read the smaller range of the outer key and the constants in each run")]
    [InlineData("m.id BETWEEN 5 AND 8 AND m.half = o.k", 15, "1,2;2,2;3,0")]
    [InlineData("m.id BETWEEN 101 AND 200 AND m.half = o.k", 203, "1,50;2,50;3,0")]
    [InlineData("m.id > 100 AND m.few = o.k", 63, "1,19;2,19;3,19")]
    [InlineData("m.rare = 5 AND m.half = o.k", 33, "1,10;2,0;3,0")]
    [InlineData("m.half = 0 AND m.few = o.k", 63, "1,20;2,0;3,20")]
    [InlineData("m.half = 0 AND m.rare = o.k + 4", 23, "1,0;2,10;3,0")]
    [InlineData("m.half = 1 AND m.id = o.k", 5, "1,0;2,1;3,0")]
    [InlineData("m.id > 100 AND m.few BETWEEN 3 AND 4 AND m.half = o.k", 123, "1,19;2,19;3,0")]
    [InlineData("m.few BETWEEN 3 AND 80 AND m.id > 1970 AND m.half = o.k", 93, "1,5;2,5;3,0")]
    public async Task Execute_ConstantsAndOuterKey_ShouldReadTheSmallerRange(string filter, int reads, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedManyAsync(engine);
        string sql = $"SELECT o.id, (SELECT COUNT(*) FROM many m WHERE {filter}) FROM o ORDER BY o.id";

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBeLessThanOrEqualTo(reads);
    }

    /// <summary>
    /// Joins under a memory budget that the rows of the frequent key exceed.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should keep neither the rows of a frequent key nor a large input in memory")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM many m JOIN z ON z.b = m.id WHERE m.half = o.k) FROM o ORDER BY o.id", "1,750;2,750;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM z JOIN many m ON z.b = m.id WHERE m.half = o.k) FROM o ORDER BY o.id", "1,750;2,750;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM many m JOIN z ON z.b = m.id WHERE m.id = o.k AND z.c > 0) FROM o ORDER BY o.id", "1,0;2,1;3,1")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM many m JOIN o p ON p.id = m.id + 0 WHERE m.half = o.k) FROM o ORDER BY o.id", "1,1;2,2;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM many m JOIN few f ON f.x = m.rare WHERE m.half = o.k) FROM o ORDER BY o.id", "1,1000;2,1000;3,0")]
    public async Task Execute_JoinWithFrequentKey_ShouldStayWithinTheBudget(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new() { StatementMemoryBudget = 100_000 });
        await using var session = await SeedManyAsync(engine);
        await session.ExecuteAsync("CREATE TABLE z (a INT, b INT, c INT, PRIMARY KEY (a, b))");
        await session.ExecuteAsync("INSERT INTO z SELECT g, g, g FROM generate_series(1, 1500) AS g");
        await session.ExecuteAsync("CREATE TABLE few (id INT PRIMARY KEY, x INT)");
        await session.ExecuteAsync("INSERT INTO few SELECT g, g FROM generate_series(1, 40) AS g");

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Starts a join at the key that the outer row supplies, or at a few rows of the other table where each leads to one row.
    /// </summary>
    /// <param name="sql">The subquery with its join.</param>
    /// <param name="reads">The most records that the statement may read.</param>
    /// <param name="expected">The number of rows for each of the three outer rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should start a join at the key of the outer row or at a few known rows")]
    // The key has 20 rows and the filter has 1,030 tags.
    [InlineData("many m JOIN tag t ON m.id = t.id WHERE m.few = o.k AND t.kind = 1", 66, "0;1;1")]
    // The filter has one tag, but half of the table refers to it.
    [InlineData("many m JOIN tag t ON m.half = t.id WHERE m.few = o.k AND t.owner = 1", 126, "0;20;0")]
    [InlineData("tag t JOIN many m ON m.half = t.id WHERE m.few = o.k AND t.owner = 1", 126, "0;20;0")]
    // The filter has two tags with one row each, and the key has half of the table.
    [InlineData("many m JOIN tag t ON m.id = t.id WHERE m.half = o.k AND t.kind = 3", 15, "1;1;0")]
    [InlineData("tag t JOIN many m ON m.id = t.id WHERE m.half = o.k AND t.kind = 3", 15, "1;1;0")]
    public async Task Execute_JoinWithKeyAndFilter_ShouldStartAtFewRows(string sql, long reads, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedManyAsync(engine);
        await session.ExecuteAsync("CREATE TABLE tag (id INT PRIMARY KEY, owner INT, kind INT)");
        await session.ExecuteAsync(
            "INSERT INTO tag SELECT g, g, CASE WHEN g < 30 THEN 1 WHEN g < 32 THEN 3 ELSE 2 END FROM generate_series(0, 99) AS g");
        await session.ExecuteAsync("INSERT INTO tag SELECT g, g, 1 FROM generate_series(10001, 11000) AS g");
        await session.ExecuteAsync("CREATE INDEX tag_owner ON tag (owner)");
        await session.ExecuteAsync("CREATE INDEX tag_kind ON tag (kind)");

        // Act
        string rows = await RowsAsync(session, $"SELECT (SELECT COUNT(*) FROM {sql}) FROM o ORDER BY o.id");

        // Assert
        rows.ShouldBe(expected);
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBeLessThanOrEqualTo(reads);
    }

    /// <summary>
    /// Hashes the small input of a join, whose size is known, and not the rows of the key.
    /// </summary>
    /// <param name="from">The two inputs in either order.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should keep the small input of a join and not the rows of the key")]
    [InlineData("many m JOIN small s ON s.x = m.free")]
    [InlineData("small s JOIN many m ON s.x = m.free")]
    public async Task Execute_JoinWithSmallInput_ShouldHashTheSmallInput(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedManyAsync(engine);
        await session.ExecuteAsync("CREATE TABLE small (id INT PRIMARY KEY, x INT)");
        await session.ExecuteAsync("INSERT INTO small SELECT g, g FROM generate_series(1, 60) AS g");

        // Act
        string rows = await RowsAsync(session,
            $"SELECT o.id, (SELECT COUNT(*) FROM {from} WHERE m.half = o.k AND s.id < 41) FROM o ORDER BY o.id");

        // Assert: 40 rows against the 1,000 rows of the key.
        rows.ShouldBe("1,20;2,20;3,0");
        session.LastStatementMetrics.ShouldNotBeNull().PeakHashMemoryBytes.ShouldBeInRange(1, 40_000);
    }

    /// <summary>
    /// Keeps the join index beside recursion, where no hash takes the place of a loop over both inputs.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Outer seek: Should not read an input again for each row of the key beside recursion")]
    public async Task Execute_JoinBesideRecursion_ShouldKeepTheJoinIndex()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedManyAsync(engine);
        await session.ExecuteAsync("CREATE TABLE z (a INT, b INT, PRIMARY KEY (a, b))");
        await session.ExecuteAsync("INSERT INTO z SELECT g, g FROM generate_series(1, 200) AS g");

        // Act
        string rows = await RowsAsync(session, recursion + "SELECT r.n, (SELECT COUNT(*) FROM many m JOIN z ON z.b = m.id WHERE m.half = r.n) FROM r");

        // Assert: 200 rows of z and one row of many for each, in each of the three runs.
        rows.ShouldBe("1,100;2,0;3,0");
        session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBeLessThanOrEqualTo(1_210);
    }

    /// <summary>
    /// Leaves out what EXISTS does not read, after the planner checked it, and stops at the first row.
    /// </summary>
    /// <param name="query">The query of EXISTS, over the outer rows (1, 0), (2, 1) and (3, 2).</param>
    /// <param name="reads">The rows that all tables give up at most.</param>
    /// <param name="expected">The outer rows with a row in the query, or an error code.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - EXISTS: Should not read its output")]
    [InlineData("SELECT o.k FROM many m WHERE m.free > 1990", 1_994, "1;2;3")]
    [InlineData("SELECT o.k, m.* FROM many m WHERE m.free > 5000 ORDER BY o.id", 2_003, "")]
    [InlineData("SELECT m.id / 0 FROM many m WHERE m.few = o.k", 6, "1;2;3")]
    [InlineData("SELECT m.id FROM many m WHERE m.few = o.k ORDER BY m.free / 0, 1", 6, "1;2;3")]
    [InlineData("SELECT DISTINCT m.free / 0 FROM many m WHERE m.few = o.k LIMIT 3", 12, "1;2;3")]
    [InlineData("SELECT 1 FROM many m WHERE 1 / (m.id - 101) < 5", 6, "1;2;3")]
    [InlineData("SELECT 1 FROM o a CROSS JOIN o b WHERE 1 / (a.id - 3) < 5", 15, "1;2;3")]
    [InlineData("SELECT m.id AS a, z.id AS b FROM many m JOIN o z ON z.id = m.id AND m.id = o.id ORDER BY b, a DESC", 9, "1;2;3")]
    [InlineData("SELECT m.id FROM many m WHERE m.few = o.k LIMIT 0", 3, "")]
    [InlineData("SELECT DISTINCT m.few FROM many m WHERE m.few = o.k OFFSET 1", 63, "")]
    [InlineData("SELECT m.id FROM many m WHERE m.few = o.k OFFSET 19", 63, "1;2;3")]
    [InlineData("SELECT m.id / 0 FROM many m WHERE m.few = o.k OFFSET 1", 63, "CS02001")]
    [InlineData("SELECT COUNT(*) FROM many m WHERE m.few = o.k + 5000", 3, "1;2;3")]
    [InlineData("SELECT MAX(m.id + o.k) FROM many m WHERE m.few = o.k + 5000", 3, "1;2;3")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY m.id) FROM many m WHERE m.few = o.k", 63, "1;2;3")]
    [InlineData("SELECT (SELECT o.k) FROM many m WHERE m.few = o.k", 63, "1;2;3")]
    [InlineData("SELECT m.few FROM many m WHERE m.few = o.k UNION SELECT 1 / 0 FROM few WHERE few.id = 0", 63, "1;2;3")]
    [InlineData("SELECT o.missing FROM many m", 0, "CS01015")]
    [InlineData("SELECT m.id FROM many m ORDER BY 2", 0, "CS02018")]
    [InlineData("SELECT ABS(m.id, 2) FROM many m", 0, "CS01006")]
    public async Task Exists_OutputOfTheQuery_ShouldNotRun(string query, int reads, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedManyAsync(engine);
        await session.ExecuteAsync("CREATE TABLE few (id INT PRIMARY KEY, x INT)");

        // Act
        string rows;
        try { rows = await RowsAsync(session, $"SELECT o.id FROM o WHERE EXISTS ({query}) ORDER BY o.id"); }
        catch (DatabaseException exception) { rows = exception.Diagnostics[0].Code; }

        // Assert
        rows.ShouldBe(expected);
        if (reads > 0) { session.LastStatementMetrics.ShouldNotBeNull().RecordsExamined.ShouldBeLessThanOrEqualTo(reads); }
    }

    /// <summary>
    /// Runs no cast of the application for a subquery that never runs, although the statement is planned with it.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should call no cast of the application while the statement is planned")]
    [InlineData("UPDATE target SET v = CASE WHEN id < 0 THEN (SELECT COUNT(*) FROM day d WHERE d.a = CAST(2 AS DATE)) ELSE 5 END")]
    [InlineData("EXPLAIN UPDATE target SET v = (SELECT COUNT(*) FROM day d WHERE d.a = CAST(2 AS DATE))")]
    public async Task Execute_CastInUnreadSubquery_ShouldNotRun(string sql)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("outer-seek");
        builder.Types.AddCast(SqlCast.Create<int, DateOnly>(SqlType.Integer, SqlType.Date, value => new DateOnly(2026, 1, 1).AddDays(value + 0 * ++calls),
            SqlCastContext.Explicit));
        await using var engine = await builder.BuildAsync();
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE day (id INT PRIMARY KEY, a DATE)");
        await session.ExecuteAsync("CREATE INDEX day_a ON day (a)");

        // Act
        await using var result = await session.ExecuteAsync(sql) as IAsyncDisposable;

        // Assert
        calls.ShouldBe(0);
    }

    /// <summary>
    /// Plans a subquery beside a recursive query as in a statement without one, casts of the application included.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Outer seek: Should call a cast of the application beside a recursive query as often as without it")]
    public async Task Execute_CastBesideRecursion_ShouldRunAsWithoutIt()
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("outer-seek");
        builder.Types.AddCast(SqlCast.Create<int, DateOnly>(SqlType.Integer, SqlType.Date, value => new DateOnly(2026, 1, 1).AddDays(value + 0 * ++calls),
            SqlCastContext.Explicit));
        await using var engine = await builder.BuildAsync();
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE day (id INT PRIMARY KEY, a DATE)");
        await session.ExecuteAsync("CREATE INDEX day_a ON day (a)");
        const string subquery = "(SELECT COUNT(*) FROM day d WHERE d.a = CAST(2 AS DATE))";

        // Act
        await using var plain = await session.ExecuteAsync("EXPLAIN SELECT t.id, " + subquery + " FROM target t") as IAsyncDisposable;
        int expected = calls;
        await using var recursive = await session.ExecuteAsync("EXPLAIN " + recursion + "SELECT r.n, " + subquery + " FROM r") as IAsyncDisposable;

        // Assert
        (calls - expected).ShouldBe(expected);
    }

    /// <summary>
    /// Runs no function of a subquery that never runs, although the statement is planned with it.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should call no function while the statement is planned")]
    [InlineData("UPDATE target SET v = (SELECT i.n FROM item i WHERE i.id = probe(5)) WHERE id < 0")]
    [InlineData("UPDATE target SET v = CASE WHEN id < 0 THEN (SELECT i.n FROM item i WHERE i.id = CAST(probe(5) AS INT)) ELSE 1 END")]
    [InlineData("EXPLAIN INSERT INTO target VALUES (9, (SELECT i.n FROM item i WHERE i.id = probe(5)))")]
    public async Task Execute_FunctionInUnreadSubquery_ShouldNotRun(string sql)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("outer-seek");
        builder.Functions.Add(SqlScalarFunction.Create<int, int>("probe", _ => ++calls, SqlFunctionVolatility.Immutable));
        await using var engine = await builder.BuildAsync();
        await using var session = await SeedAsync(engine);

        // Act
        await using var result = await session.ExecuteAsync(sql) as IAsyncDisposable;

        // Assert
        calls.ShouldBe(0);
    }

    /// <summary>
    /// Compares a table with a value of the row that the same statement changes.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Outer seek: Should read the keys from before the statement")]
    public async Task Update_SubqueryOverTheTarget_ShouldReadTheKeysFromBefore()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);
        const string update = "UPDATE item SET ord = ord + 1, kind = (SELECT COUNT(*) FROM item i WHERE i.ord = item.ord)";

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + update, '|');
        await session.ExecuteAsync(update);
        await session.ExecuteAsync(update);

        // Assert
        plan.ShouldContain("item_ord|ord = outer.ord");
        (await RowsAsync(session, "SELECT kind, COUNT(*), MIN(ord), MAX(ord) FROM item GROUP BY kind")).ShouldBe("10,300,3,32");
    }

    /// <summary>
    /// Reads the current rows after the index of a kept statement is gone.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Outer seek: Should see rows that other statements change, and scan when the index is dropped")]
    public async Task Execute_ChangedRowsAndDroppedIndex_ShouldReadTheCurrentRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);
        const string sql = "SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ord = o.id) FROM ord o WHERE o.id < 3";

        // Act
        await session.ExecuteAsync("DELETE FROM item WHERE id = 1");
        await session.ExecuteAsync("UPDATE item SET ord = 1 WHERE id IN (2, 32)");
        string changed = await RowsAsync(session, sql);
        await session.ExecuteAsync("DROP INDEX item_ord ON item");
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string scanned = await RowsAsync(session, sql);

        // Assert
        changed.ShouldBe("1,11;2,8");
        plan.ShouldNotMatch(@"(?:IndexOnlyScan|IndexSeek)\|(?![^;]*; keeps_rows=)[^;]*= outer\.");
        scanned.ShouldBe(changed);
    }

    /// <summary>
    /// Compares a statement beside a recursive query with the same statement alone.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Outer seek: Should give the same rows beside a recursive query")]
    [InlineData("SELECT COUNT(*) FROM item i WHERE i.id = 4 AND 10 / (i.n - 5) < 0")]
    [InlineData("SELECT COUNT(*) FROM item i JOIN ord o ON o.id = i.ord WHERE i.id = 4 AND 10 / (i.n - 5) < 0")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id = 4 AND CAST(o.word AS INT) = 4")]
    [InlineData("SELECT o.id, i.id FROM ord o LEFT JOIN item i ON i.id = 4 AND i.ord = o.id WHERE o.id < 6 ORDER BY 1")]
    public async Task Execute_BesideRecursion_ShouldGiveTheRowsOfTheStatementAlone(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("outer-seek", new());
        await using var session = await SeedAsync(engine);

        // Act
        string alone = await RowsAsync(session, sql);
        string beside = await RowsAsync(session, recursion + sql);

        // Assert
        beside.ShouldBe(alone);
    }

    // Item i has order (i - 1) % 30 + 1, so orders 31 and 32 have none.
    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE ord (id INT NOT NULL, kind INT, name TEXT, code CHAR(4), word TEXT)");
        await session.ExecuteAsync("CREATE TABLE item (id INT NOT NULL, ord INT, n INT, kind INT, wide BIGINT, name TEXT, ci TEXT COLLATE case_insensitive, " +
            "code CHAR(4), word VARCHAR(5), free INT, part INT)");
        await session.ExecuteAsync("CREATE TABLE target (id INT PRIMARY KEY, v BIGINT)");
        await session.ExecuteAsync("CREATE UNIQUE INDEX ord_id ON ord (id)");
        await session.ExecuteAsync("CREATE UNIQUE INDEX item_id ON item (id)");
        foreach (string column in new[] { "ord", "wide", "name", "ci", "code", "word" })
        {
            await session.ExecuteAsync($"CREATE INDEX item_{column} ON item ({column})");
        }
        await session.ExecuteAsync("CREATE INDEX item_kind_n ON item (kind, n)");
        await session.ExecuteAsync("CREATE INDEX item_part ON item (part) WHERE part < 5");
        await session.ExecuteAsync("INSERT INTO ord VALUES " + string.Join(", ", Enumerable.Range(1, 32)
            .Select(i => $"({i}, {i % 2}, 'n{i}', 'n{i}', '{(i == 4 ? "4" : "x")}')")));
        await session.ExecuteAsync("INSERT INTO item VALUES " + string.Join(", ", Enumerable.Range(1, 300).Select(i => (Id: i, Order: (i - 1) % 30 + 1))
            .Select(row => $"({row.Id}, {row.Order}, {row.Order}, {row.Id % 2 * (row.Id % 4 / 2)}, {(row.Id == 300 ? "9000000000" : row.Order)}, " +
                $"'n{row.Id}', 'n{row.Id}', 'n{row.Id}', {(row.Id == 1 ? "'n1'" : "NULL")}, {row.Order}, {row.Order})")));
        await session.ExecuteAsync("INSERT INTO target VALUES (1, 0), (2, 0), (3, 0)");
        return session;
    }

    // Of the 2,000 rows, 1,000 have each value of half, 20 have each value of few and 10 have rare = 5.
    private static async Task<SqlDatabaseSession> SeedManyAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE o (id INT PRIMARY KEY, k INT)");
        await session.ExecuteAsync("INSERT INTO o VALUES (1, 0), (2, 1), (3, 2)");
        await session.ExecuteAsync("CREATE TABLE many (id INT PRIMARY KEY, half INT, few INT, rare INT, free INT)");
        await session.ExecuteAsync("INSERT INTO many SELECT g, g % 2, g % 100, CASE WHEN g % 200 = 0 THEN 5 ELSE 1 END, g FROM generate_series(1, 2000) AS g");
        foreach (string column in new[] { "half", "few", "rare" }) { await session.ExecuteAsync($"CREATE INDEX many_{column} ON many ({column})"); }
        return session;
    }

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql, char separator = ',')
        => await ReadAsync((DatabaseResultSet)await session.ExecuteAsync(sql), separator);

    private static async Task<string> ReadAsync(DatabaseResultSet result, char separator)
    {
        await using var owned = result;
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            var values = new object?[row.FieldCount];
            for (int i = 0; i < values.Length; i++) { values[i] = row.GetValue(i); }
            rows.Add(string.Join(separator, values));
        }
        return string.Join(';', rows);
    }
}
