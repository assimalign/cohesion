using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Runs a subquery once per outer row where no index has the key. The statement keeps the rows of its table
/// by the key after the first run. The expected rows are those of PostgreSQL 16.
/// </summary>
public sealed class SqlKeyedScanTests
{
    /// <summary>
    /// Compares a column of an unindexed table with a value of an enclosing row in every place of a query.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="key">The table and the key that EXPLAIN shows.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should keep the rows of a subquery by its key")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.k = o.k) ORDER BY o.id", "item||k = outer.k", "1;2;4")]
    [InlineData("SELECT o.id FROM ord o WHERE NOT EXISTS (SELECT 1 FROM item i WHERE o.k = i.k) ORDER BY o.id", "item||k = outer.k", "3;5")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id + 2 IN (SELECT i.id FROM item i WHERE i.k = o.k) ORDER BY o.id", "item||k = outer.k", "1;4")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id NOT IN (SELECT i.id FROM item i WHERE i.k = o.k) ORDER BY o.id", "item||k = outer.k", "3;4;5")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id = ANY (SELECT i.id FROM item i WHERE i.k = o.k) ORDER BY o.id", "item||k = outer.k", "1;2")]
    [InlineData("SELECT o.id FROM ord o WHERE o.id >= ALL (SELECT i.id FROM item i WHERE i.k = o.k) ORDER BY o.id", "item||k = outer.k", "2;3;5")]
    [InlineData("SELECT o.id, cardinality(ARRAY(SELECT i.id FROM item i WHERE i.k = o.k)) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, l.id FROM ord o CROSS JOIN LATERAL (SELECT i.id FROM item i WHERE i.k = o.k) l ORDER BY o.id, l.id", "item||k = outer.k", "1,1;1,3;1,6;2,2;4,1;4,3;4,6")]
    [InlineData("SELECT o.id, l.id FROM ord o LEFT JOIN LATERAL (SELECT i.id FROM item i WHERE i.k = o.k ORDER BY i.id DESC LIMIT 1) l ON TRUE ORDER BY o.id", "item||k = outer.k", "1,6;2,2;3,;4,6;5,")]
    [InlineData("SELECT o.k, COUNT(*) FROM ord o GROUP BY o.k HAVING EXISTS (SELECT 1 FROM item i WHERE i.k = o.k) ORDER BY o.k", "item||k = outer.k", "10,2;20,1")]
    [InlineData("SELECT o.id, p.id FROM ord o JOIN ord p ON p.id = o.id AND EXISTS (SELECT 1 FROM item i WHERE i.k = o.k) ORDER BY o.id", "item||k = outer.k", "1,1;2,2;4,4")]
    [InlineData("SELECT o.id FROM ord o ORDER BY (SELECT MAX(i.id) FROM item i WHERE i.k = o.k) DESC NULLS LAST, o.id", "item||k = outer.k", "1;4;2;3;5")]
    [InlineData("SELECT o.id, (SELECT i.id FROM item i WHERE i.k = o.k ORDER BY i.id DESC LIMIT 1) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,6;2,2;3,;4,6;5,")]
    [InlineData("SELECT o.id, (SELECT SUM(i.v) FROM item i WHERE i.k = o.k GROUP BY i.k) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,12;2,6;3,;4,12;5,")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM (SELECT i.t FROM item i WHERE i.k = o.k GROUP BY ROLLUP (i.t)) g) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,2;3,1;4,3;5,1")]
    [InlineData("SELECT o.id, (SELECT MAX(w.r) FROM (SELECT ROW_NUMBER() OVER (ORDER BY i.id) AS r FROM item i WHERE i.k = o.k) w) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,1;3,;4,3;5,")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND i.v > 0) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,2;2,1;3,0;4,2;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND i.id > o.id) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,2;2,0;3,0;4,1;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND i.t = o.t) FROM ord o ORDER BY o.id", "item||k = outer.k AND t = outer.t", "1,2;2,0;3,0;4,2;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k IS NOT DISTINCT FROM o.k) FROM ord o ORDER BY o.id", "item||k IS NOT DISTINCT FROM outer.k", "1,3;2,1;3,1;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k IS NOT DISTINCT FROM o.k AND i.t = o.t) FROM ord o ORDER BY o.id", "item||k IS NOT DISTINCT FROM outer.k AND t = outer.t", "1,2;2,0;3,0;4,2;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.n = o.d) FROM ord o ORDER BY o.id", "item||n = outer.d", "1,2;2,1;3,0;4,2;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.ci = o.t) FROM ord o ORDER BY o.id", "item||ci = outer.t", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.c = o.c) FROM ord o ORDER BY o.id", "item||c = outer.c", "1,2;2,1;3,0;4,2;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k * 2 - 10) FROM ord o ORDER BY o.id", "item||k = (expression)", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE CAST(i.k AS BIGINT) = o.k) FROM ord o ORDER BY o.id", "item||(expression) = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND 30 / (i.v + 1) > 3) FROM ord o WHERE o.k = 20 ORDER BY o.id", "item||k = outer.k", "2,1")]
    [InlineData("SELECT o.id, (SELECT (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND i.id > p.id) FROM ord p WHERE p.id = 1) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,2;2,1;3,0;4,2;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND EXISTS (SELECT 1 FROM note n WHERE n.item = i.id)) FROM ord o ORDER BY o.id", "note||item = outer.id", "1,2;2,1;3,0;4,2;5,0")]
    [InlineData("SELECT q.g, (SELECT COUNT(*) FROM item i WHERE i.k = q.g) FROM (SELECT o.k AS g FROM ord o WHERE o.id < 3) q ORDER BY q.g", "item||k = outer.g", "10,3;20,1")]
    [InlineData("WITH q AS (SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k) AS n FROM ord o) SELECT q.id, q.n FROM q ORDER BY q.id", "item||k = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i JOIN note n ON n.item = i.id WHERE i.k = o.k) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM note n JOIN item i ON n.item = i.id WHERE i.k = o.k) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i LEFT JOIN note n ON n.item = i.id WHERE i.k = o.k) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,4;2,1;3,0;4,4;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(i.id) FROM note n LEFT JOIN item i ON i.k = o.k AND n.item = i.id) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM note n LEFT JOIN item i ON i.k = o.k AND n.item = i.id) FROM ord o ORDER BY o.id", "item||k = outer.k", "1,4;2,4;3,4;4,4;5,4")]
    public async Task Execute_SubqueryWithoutIndex_ShouldKeepRowsByKey(string sql, string key, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldContain("|KeyedTableScan|dbo." + key + "; keeps_rows=from_second_run|");
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Writes with a subquery that runs once per row.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The changed rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should keep the rows that a written row looks up")]
    [InlineData("UPDATE ord SET v = (SELECT SUM(i.v) FROM item i WHERE i.k = ord.k) WHERE id < 6 RETURNING id, v", "1,12;2,6;3,;4,12;5,")]
    [InlineData("UPDATE ord SET v = 7 WHERE EXISTS (SELECT 1 FROM item i WHERE i.k = ord.k) RETURNING id, v", "1,7;2,7;4,7")]
    [InlineData("UPDATE ord SET k = (SELECT MAX(p.k) FROM ord p WHERE p.t = ord.t) + 1 RETURNING id, k", "1,11;2,21;3,;4,11;5,41")]
    [InlineData("DELETE FROM ord WHERE NOT EXISTS (SELECT 1 FROM item i WHERE i.k = ord.k) RETURNING id, v", "3,0;5,0")]
    [InlineData("DELETE FROM ord WHERE (SELECT COUNT(*) FROM ord p WHERE p.t = ord.t) > 1 RETURNING id, v", "1,0;4,0")]
    [InlineData("INSERT INTO ord (id, v) SELECT o.id + 10, (SELECT COUNT(*) FROM ord p WHERE p.t = o.t) FROM ord o RETURNING id, v", "11,2;12,1;13,0;14,2;15,1")]
    [InlineData("MERGE INTO ord USING item ON ord.id = item.id WHEN MATCHED AND EXISTS (SELECT 1 FROM note n WHERE n.item = item.id) THEN UPDATE SET v = (SELECT COUNT(*) FROM item i WHERE i.k = item.k) " +
        "WHEN NOT MATCHED THEN INSERT (id, v) VALUES (item.id, (SELECT COUNT(*) FROM item i WHERE i.k = item.k)) RETURNING ord.id, ord.v", "1,3;2,1;3,3;6,3")]
    public async Task Write_SubqueryWithoutIndex_ShouldKeepRowsByKey(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldContain("|KeyedTableScan|");
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Runs statements that have no key, or whose condition must be checked for every row.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should read the table where a key would change what the condition does")]
    [InlineData("SELECT o.id FROM ord o WHERE o.k IN (SELECT i.k FROM item i) ORDER BY o.id", "1;2;4")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.k > o.k) ORDER BY o.id", "1;2;4")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.k = o.k OR i.id = o.id) ORDER BY o.id", "1;2;3;4;5")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.k = i.id * 10 AND i.id <= o.id) ORDER BY o.id", "1;2;3;4;5")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.k = ABS(o.k)) ORDER BY o.id", "1;2;4")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE GEN_RANDOM_UUID() IS NOT NULL AND i.k = o.k) ORDER BY o.id", "1;2;4")]
    [InlineData("SELECT o.id FROM ord o WHERE EXISTS (SELECT 1 FROM item i WHERE i.v + 1 > 0 AND i.k = o.k) ORDER BY o.id", "1;2;4")]
    [InlineData("SELECT o.id FROM ord o JOIN item i ON i.k = o.k WHERE i.id > 2 ORDER BY o.id, i.id", "1;1;4;4")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM note n LEFT JOIN item i ON n.item = i.id WHERE i.k = o.k OR i.k IS NULL) FROM ord o ORDER BY o.id", "1,3;2,1;3,0;4,3;5,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM note n LEFT JOIN item i ON n.item = i.id WHERE i.k IS NOT DISTINCT FROM o.k) FROM ord o ORDER BY o.id", "1,3;2,1;3,0;4,3;5,0")]
    public async Task Execute_SubqueryWithoutKey_ShouldReadTheTable(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldNotContain("KeyedTableScan");
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Fails in a term of the condition, or in the outer value, after the statement kept its rows.
    /// </summary>
    /// <param name="rows">The outer rows, which run the subquery in the order of their numbers.</param>
    /// <param name="condition">The condition of the subquery over <c>item i</c> and <c>ord o</c>.</param>
    /// <param name="expected">The code of the failure, or null when no compared row fails.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should fail where a check of every row fails")]
    [InlineData("o.id <> 3", "i.k = o.k AND 30 / i.v > 0", "CS02001")]
    [InlineData("o.id <> 3", "30 / i.v > 0 AND i.k = o.k", "CS02001")]
    [InlineData("o.id <> 3", "i.k = 30 AND i.k = o.k AND 30 / (i.id - 5) > 0", null)]
    [InlineData("o.id <> 3", "i.k = o.k AND 30 / (i.id - 5) > 0", null)]
    [InlineData("o.id <> 3", "i.k = o.k AND i.v / (i.id - 4) >= 0", "CS02001")]
    [InlineData("o.id <> 3", "i.k = o.k * 1000000000000000000", "CS02002")]
    [InlineData("o.id <> 3", "i.id > 100 AND i.k = o.k * 1000000000000000000", null)]
    [InlineData("o.id <> 3", "i.k = o.k AND i.t = o.t AND 30 / (o.id - 4) > 0", "CS02001")]
    [InlineData("o.id <> 3", "i.k = o.k AND i.t = o.t AND 30 / (o.id - 2) > 0", "CS02001")]
    [InlineData("o.id <> 3", "i.id <> 4 AND i.k = o.k AND i.t = o.t AND 30 / (o.id - 2) > 0", null)]
    [InlineData("o.id < 4", "i.k = o.k AND 30 / (i.id - 5) > 0", "CS02001")]
    [InlineData("o.id <> 3", "i.k = o.k AND CASE WHEN o.id < 4 THEN 1 WHEN i.id = 4 THEN 1 / (i.id - 4) WHEN i.id = 6 THEN i.k * 1000000000000000000 ELSE 1 END > 0", "CS02001")]
    public async Task Execute_FailingTerm_ShouldFailAsTheScanDoes(string rows, string condition, string? expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);

        // Act
        string? code = null;
        try { await RowsAsync(session, $"SELECT o.id, (SELECT COUNT(*) FROM item i WHERE {condition}) FROM ord o WHERE {rows} ORDER BY o.id"); }
        catch (SqlEvaluationException exception) { code = exception.Diagnostics[0].Code; }

        // Assert
        code.ShouldBe(expected);
    }

    /// <summary>
    /// Compares half of a surrogate pair, which has no equal, in the second run and in a term beside the key.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">The rows of the statement, or null when the comparison fails.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should compare half of a surrogate pair where the scan does")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.t = o.s) FROM (VALUES (1, 'a'), (2, @p)) AS o(id, s)", null)]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.v < 0 AND i.t = o.s) FROM (VALUES (1, 'a'), (2, @p)) AS o(id, s)", "1,0;2,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k AND i.t = o.s) FROM (VALUES (1, 10, 'a'), (2, 11, 'a'), (3, 11, @p)) AS o(id, k, s)", "1,2;2,0;3,0")]
    [InlineData("SELECT o.id, (SELECT COUNT(*) FROM item i JOIN (SELECT CASE WHEN o.id < 4 THEN 'a' ELSE @p END AS s) d ON d.s = i.t WHERE i.k = o.k) FROM ord o WHERE o.id IN (1, 2, 5)", null)]
    public async Task Execute_HalfSurrogatePair_ShouldFailWhereItIsCompared(string sql, string? expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);
        var parameters = new Dictionary<string, object?> { ["p"] = "a\ud800" };

        // Act
        string? rows = null;
        try { rows = await RowsAsync(session, sql, parameters: parameters); }
        catch (DatabaseException) { /* The comparison fails. */ }

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Counts the rows that a statement keeps.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="expected">What EXPLAIN ANALYZE prints.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should keep no row before the second run and only the rows it read")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id = 7 AND EXISTS (SELECT 1 FROM i WHERE i.k = o.k)", "kept_rows=0")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id < 0 AND EXISTS (SELECT 1 FROM i WHERE i.k = o.k)", "kept_rows=0")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id < 5 AND EXISTS (SELECT 1 FROM i WHERE i.k = o.k)", "kept_rows=4")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.one = o.one)", "kept_rows=1")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k)", "kept_rows=100")]
    [InlineData("SELECT COUNT(*) FROM o WHERE NOT EXISTS (SELECT 1 FROM i WHERE i.k = o.k + 1000)", "kept_rows=500")]
    [InlineData("SELECT COUNT(*) FROM o WHERE NOT EXISTS (SELECT 1 FROM i WHERE i.k = o.k + 1000 AND i.id > 450)", "kept_rows=50")]
    [InlineData("SELECT COUNT(*) FROM o WHERE NOT EXISTS (SELECT 1 FROM i WHERE i.unknown = o.k)", "kept_rows=0")]
    [InlineData("SELECT COUNT(*) FROM o WHERE NOT EXISTS (SELECT 1 FROM i JOIN i AS j ON j.id = i.id WHERE i.k = o.k + 1000)", "kept_rows=500")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i JOIN i AS j ON j.id = i.id WHERE i.k = o.k)", "kept_inner_rows=500")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i AS j JOIN i ON j.id = i.id WHERE i.k = o.k)", "kept_inner_rows=500")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i AS j JOIN o AS p ON j.id = p.id WHERE p.k = o.k)", "kept_inner_rows=500")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i JOIN i AS j ON j.id = i.id WHERE i.k = o.k AND j.id > 400)", "kept_inner_rows=100")]
    [InlineData("SELECT COUNT(*) FROM counts WHERE n = 5", "kept_rows=500")]
    public async Task ExplainAnalyze_KeyedScan_ShouldPrintTheKeptRows(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedManyAsync(engine);

        // Act
        string plan = await RowsAsync(session, "EXPLAIN ANALYZE " + sql, '|');

        // Assert
        plan.ShouldMatch(expected + @"\b");
    }

    /// <summary>
    /// Runs statements whose rows find no room beside the rest of the statement.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <param name="budget">The memory budget of a statement in bytes.</param>
    /// <param name="status">What EXPLAIN ANALYZE prints.</param>
    /// <param name="expected">The rows of the statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should read the table when its rows do not fit")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id <= 90 AND EXISTS (SELECT 1 FROM i WHERE i.k = o.k)", 65536, "kept_status=did_not_fit", "90")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id <= 20 AND EXISTS (SELECT 1 FROM i WHERE i.k = o.k)", 1048576, "kept_rows=20", "20")]
    [InlineData("SELECT MIN(n), MAX(n) FROM (SELECT (SELECT COUNT(*) FROM i WHERE i.k = o.k) AS n FROM o WHERE id <= 20) AS q", 65536, "kept_status=did_not_fit", "5,5")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id <= 20 AND EXISTS (SELECT 1 FROM i JOIN i AS j ON j.id = i.id WHERE i.k = o.k AND i.id > 400)", 262144, "kept_first_status=did_not_fit", "20")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id <= 20 AND EXISTS (SELECT 1 FROM i AS j JOIN i ON j.id = i.id WHERE i.k = o.k AND i.id > 400)", 262144, "kept_first_status=did_not_fit", "20")]
    [InlineData("SELECT (SELECT COUNT(DISTINCT i.wide) + COUNT(DISTINCT i.id) FROM i WHERE i.one = o.one) FROM o WHERE id < 4", 524288, "kept_status=did_not_fit", "1000;1000;1000")]
    [InlineData("SELECT MIN(n), MAX(n) FROM (SELECT (SELECT COUNT(*) FROM i WHERE i.k = o.k AND i.id > 1) AS n FROM o WHERE id <= 20) AS q", 65536, "kept_status=did_not_fit", "4,5")]
    [InlineData("SELECT COUNT(*) FROM o WHERE id <= 20 AND EXISTS (SELECT 1 FROM i AS j JOIN i ON j.id = i.id WHERE i.one = o.one)", 700000, "kept_first_status=did_not_fit", "20")]
    [InlineData("SELECT COUNT(*) FROM (SELECT DISTINCT wide FROM i WHERE EXISTS (SELECT 1 FROM o WHERE o.k = i.k)) AS q", 480000, "kept_rows=100; kept_status=did_not_fit", "500")]
    public async Task Execute_RowsBeyondTheBudget_ShouldReadTheTable(string sql, long budget, string status, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new() { StatementMemoryBudget = budget });
        await using var session = await SeedManyAsync(engine, fullWidth: true);

        // Act
        string rows = await RowsAsync(session, sql);
        var metrics = session.LastStatementMetrics!;
        string plan = await RowsAsync(session, "EXPLAIN ANALYZE " + sql, '|');

        // Assert
        rows.ShouldBe(expected);
        plan.ShouldContain(status);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.Spill?.Kept?.Bytes.ShouldBe(0);
    }

    /// <summary>
    /// Joins tables whose rows do not fit in the memory of the statement. Each run reads them, and the join gets the rows of the key and no others.
    /// </summary>
    /// <param name="query">The FROM list and the conditions of the subquery.</param>
    /// <param name="budget">The memory budget of a statement in bytes.</param>
    /// <param name="pairs">The pairs of rows that the twenty runs compare.</param>
    /// <param name="expected">The joined rows of all runs.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should join only the rows of the key in a run that reads the table")]
    [InlineData("i JOIN i AS j ON j.id = i.id WHERE i.k = o.k", 262144, 100, "100")]
    [InlineData("i, i AS j WHERE j.id = i.id AND i.k = o.k", 30000, 100, "100")]
    [InlineData("i, i AS j WHERE j.k = i.k AND i.id = o.id AND j.k = o.k", 30000, 100, "100")]
    [InlineData("o AS p JOIN i ON p.one = i.one WHERE i.k = o.k AND p.k = o.k", 30000, 100, "100")]
    [InlineData("o AS p, i WHERE p.one = i.one AND i.k = o.k AND p.k = o.k", 30000, 100, "100")]
    [InlineData("i JOIN i AS j ON j.id < i.id WHERE i.k = o.k AND j.k = o.k", 30000, 500, "200")]
    [InlineData("i, i AS j WHERE j.id < i.id AND i.k = o.k AND j.k = o.k", 30000, 500, "200")]
    [InlineData("o AS p LEFT JOIN i ON i.k = o.k AND p.id > i.id", 30000, 10000, "2000")]
    public async Task Execute_JoinBeyondTheBudget_ShouldCompareTheRowsOfTheKey(string query, long budget, long pairs, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new() { StatementMemoryBudget = budget });
        await using var session = await SeedManyAsync(engine);

        // Act
        string rows = await RowsAsync(session, $"SELECT SUM(n) FROM (SELECT (SELECT COUNT(*) FROM {query}) AS n FROM o WHERE id <= 20) AS q");

        // Assert
        rows.ShouldBe(expected);
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBe(pairs);
    }

    /// <summary>
    /// Joins a row whose second key is NULL. The first run reads the table, and the term behind the keys fails for that row.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should fail in the first run of a join where a check of every row fails")]
    public async Task Execute_FailingTermOfAJoin_ShouldFailInTheFirstRun()
    {
        // Arrange
        const string sql = "SELECT COUNT(*) FROM o WHERE id = 3 AND EXISTS " +
            "(SELECT 1 FROM i JOIN i AS j ON j.id = i.id WHERE i.k = o.k AND i.unknown = o.k AND 10 / (i.id - 3) > 0)";
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedManyAsync(engine);

        // Act
        var failure = await Should.ThrowAsync<SqlEvaluationException>(() => RowsAsync(session, sql));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS02001");
    }

    /// <summary>
    /// Runs a join whose first run does not fit, because it keeps a wide row of its second table. It starts again at that table then,
    /// and what the first step keeps for the other direction is not used.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should find the same rows when a join starts again at its other table")]
    public async Task Execute_JoinThatStartsAtItsOtherTable_ShouldFindTheSameRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new() { StatementMemoryBudget = 14700 });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE wide (id INT PRIMARY KEY, body TEXT, n INT)");
        await session.ExecuteAsync("CREATE INDEX wide_n ON wide (n)");
        await session.ExecuteAsync("INSERT INTO wide VALUES (1, RPAD('n', 1500, 'x'), 1)");
        await session.ExecuteAsync("INSERT INTO wide VALUES (2, RPAD('n', 1500, 'x'), 2)");
        await session.ExecuteAsync("CREATE TABLE tag (id INT PRIMARY KEY, k INT, v INT)");
        await session.ExecuteAsync("INSERT INTO tag VALUES (1, 1, 4), (2, 2, 5), (3, 2, 6)");

        // Act
        string rows = await RowsAsync(session, "SELECT o.v, (SELECT SUM(t.id * g.n) FROM wide w, tag t, " +
            "(SELECT DISTINCT s.n FROM GENERATE_SERIES(1, 60) AS s(n)) g WHERE w.id = o.v AND w.n = t.k) FROM (VALUES (1), (2)) o(v)");

        // Assert
        rows.ShouldBe("1,1830;2,9150");
        session.LastStatementMetrics.ShouldNotBeNull().JoinCandidatePairs.ShouldBe(183);
    }

    /// <summary>
    /// Asks twice for the nested loop that takes the place of a hash. Every run of a correlated join asks for it, and a step finds
    /// what it kept by itself.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should compare with the same loop in every run")]
    public void CompareInsteadOfHash_EveryRun_ShouldReturnOneLoop()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var kept = new SqlKeptRows(metrics, 65536);
        metrics.BeginSpill().Kept = kept;
        var step = new SqlJoinStep(1, SqlJoinType.Inner, null, null) { Hash = new SqlHashJoinPath([0], [0], [Collation.Binary]) };

        // Act
        var first = metrics.CompareInsteadOfHash(step);
        var second = metrics.CompareInsteadOfHash(step);
        var other = metrics.CompareInsteadOfHash(step with { Binding = 2 });

        // Assert
        first.ShouldBe(step with { Hash = null });
        second.ShouldBeSameAs(first);
        other.Binding.ShouldBe(2);
    }

    /// <summary>
    /// Ends each kind of statement, by its last row or by a failure.
    /// </summary>
    /// <param name="sql">The statement.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should give the memory back at the end of the statement")]
    [InlineData("SELECT id FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k)")]
    [InlineData("SELECT id FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k) LIMIT 5")]
    [InlineData("SELECT id FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k) ORDER BY id DESC")]
    [InlineData("SELECT k, COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k) GROUP BY k")]
    [InlineData("SELECT id FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k) UNION SELECT id FROM i WHERE EXISTS (SELECT 1 FROM o WHERE i.k = o.k)")]
    [InlineData("SELECT q.n FROM (SELECT (SELECT COUNT(*) FROM i WHERE i.k = o.k) AS n FROM o) AS q")]
    [InlineData("SELECT o.id, l.id FROM o CROSS JOIN LATERAL (SELECT i.id FROM i WHERE i.k = o.k) AS l")]
    [InlineData("SELECT g, (SELECT COUNT(*) FROM i WHERE i.k = g) FROM generate_series(1, 9) AS g")]
    [InlineData("SELECT v.x, (SELECT COUNT(*) FROM i WHERE i.k = v.x) FROM (VALUES (1), (2), (3)) AS v(x)")]
    [InlineData("SELECT (SELECT COUNT(*) FROM i WHERE i.k = o.k) / (o.id - 9) FROM o")]
    [InlineData("SELECT (SELECT i.id FROM i WHERE i.k = o.k AND i.id < o.id * 60) FROM o")]
    [InlineData("SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i JOIN i AS j ON j.id = i.id WHERE i.k = o.k)")]
    [InlineData("UPDATE o SET one = (SELECT COUNT(*) FROM i WHERE i.k = o.k)")]
    [InlineData("UPDATE o SET one = (SELECT COUNT(*) FROM i WHERE i.k = o.k) / (id - 9)")]
    [InlineData("DELETE FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k)")]
    [InlineData("INSERT INTO i (id, k) SELECT id + 1000, (SELECT COUNT(*) FROM i WHERE i.k = o.k) FROM o")]
    [InlineData("INSERT INTO i (id, k) VALUES (1001, (SELECT COUNT(*) FROM o WHERE EXISTS (SELECT 1 FROM i WHERE i.k = o.k)))")]
    [InlineData("MERGE INTO o USING i ON o.id = i.id WHEN MATCHED THEN UPDATE SET one = (SELECT COUNT(*) FROM i AS j WHERE j.k = i.k)")]
    [InlineData("SELECT matches(id) FROM o")]
    [InlineData("SELECT * FROM counts")]
    public async Task Execute_EndOfStatement_ShouldReleaseTheKeptRows(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedManyAsync(engine);

        // Act
        try { await using var result = await session.ExecuteAsync(sql) as DatabaseResultSet; }
        catch (DatabaseException) { /* Three of the statements fail in their ninth row. */ }
        var kept = session.LastStatementMetrics!.Spill?.Kept;

        // Assert
        kept.ShouldNotBeNull();
        kept.Bytes.ShouldBe(0);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
    }

    /// <summary>
    /// Reads the rows of one key in a run that scans and in runs that look them up.
    /// </summary>
    /// <param name="query">The rows of one key, over <c>o</c>.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should give the rows of a key in the order of the scan")]
    [InlineData("SELECT i.id FROM i WHERE i.one = o.one AND i.id % 7 = 3")]
    [InlineData("SELECT i.id FROM i WHERE i.k IS NOT DISTINCT FROM o.one")]
    [InlineData("SELECT i.id FROM i WHERE i.k = o.one AND i.id / o.one > 0")]
    [InlineData("SELECT j.id FROM i JOIN i AS j ON j.k = i.k WHERE i.k = o.one")]
    [InlineData("SELECT j.id FROM i AS j JOIN i ON j.k = i.k WHERE i.k = o.one")]
    [InlineData("SELECT i.id FROM i AS j JOIN i ON j.k = i.k WHERE i.k = o.one")]
    [InlineData("SELECT j.id FROM i AS j JOIN o AS p ON j.k = p.k WHERE p.one = o.one AND p.k < 40")]
    public async Task Execute_RowsOfAKey_ShouldKeepTheirOrder(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedManyAsync(engine);

        // Act
        var runs = (await RowsAsync(session, $"SELECT ARRAY_TO_STRING(ARRAY({query}), ' ') FROM o WHERE id <= 4")).Split(';');

        // Assert
        runs.Length.ShouldBe(4);
        runs[0].ShouldContain(" ");
        runs.ShouldAllBe(run => run == runs[0]);
    }

    /// <summary>
    /// Changes the table between two statements of one text and inside a statement that reads its own rows.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should read the rows of the snapshot of each statement")]
    public async Task Execute_ChangedTable_ShouldReadItAgain()
    {
        // Arrange
        const string sql = "SELECT o.id, (SELECT COUNT(*) FROM item i WHERE i.k = o.k) FROM ord o ORDER BY o.id";
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);

        // Act
        string before = await RowsAsync(session, sql);
        await session.ExecuteAsync("BEGIN");
        await session.ExecuteAsync("INSERT INTO item (id, k) SELECT i.id + 10, i.k FROM item i WHERE EXISTS (SELECT 1 FROM ord o WHERE o.k = i.k)");
        string own = await RowsAsync(session, sql);
        await session.ExecuteAsync("ROLLBACK");
        string after = await RowsAsync(session, sql);

        // Assert
        before.ShouldBe("1,3;2,1;3,0;4,3;5,0");
        own.ShouldBe("1,6;2,2;3,0;4,6;5,0");
        after.ShouldBe(before);
    }

    /// <summary>
    /// Calls a function that counts the rows of the written table after each written row.
    /// </summary>
    /// <param name="sql">The statement, which returns the count after each of its rows.</param>
    /// <param name="expected">The counts.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should read the rows that the statement itself wrote")]
    [InlineData("INSERT INTO i (id, k) SELECT id + 1000, 1 FROM o WHERE id < 5 RETURNING written(1)", "6;7;8;9")]
    [InlineData("INSERT INTO i (id, k) VALUES (1001, 1), (1002, 1), (1003, 1), (1004, 1) RETURNING written(1)", "6;7;8;9")]
    [InlineData("INSERT INTO o (id, k) SELECT g, 1 FROM generate_series(98, 102) AS g ON CONFLICT (id) DO UPDATE SET k = 1 RETURNING keys(1)", "2;3;4;5;6")]
    [InlineData("UPDATE i SET k = 1 WHERE id < 5 RETURNING written(1)", "5;6;7;8")]
    [InlineData("UPDATE i SET k = 1 FROM o WHERE i.id = o.id AND o.id < 5 RETURNING written(1)", "5;6;7;8")]
    [InlineData("DELETE FROM i WHERE k = 1 RETURNING written(1)", "4;3;2;1;0")]
    public async Task Write_FunctionOverTheWrittenTable_ShouldReadItsRows(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedManyAsync(engine);
        await session.ExecuteAsync("CREATE FUNCTION written(p INT) RETURNS BIGINT VOLATILE RETURN (SELECT COUNT(*) FROM i WHERE i.k = p)");
        await session.ExecuteAsync("CREATE FUNCTION keys(p INT) RETURNS BIGINT VOLATILE RETURN (SELECT COUNT(*) FROM o WHERE o.k = p)");

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Compares labels of an enum, which are equal by their type and not by their text.
    /// </summary>
    /// <param name="condition">The condition of the subquery over <c>face f</c> and the enclosing <c>face g</c>.</param>
    /// <param name="expected">The number of rows with a partner.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should read the table for a key that is an enum")]
    [InlineData("f.e = g.e", "3")]
    [InlineData("CAST(f.e AS TEXT) = g.t", "2")]
    public async Task Execute_EnumKey_ShouldReadTheTable(string condition, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TYPE mood AS ENUM ('sad', 'ok', 'happy')");
        await session.ExecuteAsync("CREATE TABLE face (e mood, t TEXT)");
        await session.ExecuteAsync("INSERT INTO face VALUES ('sad', 'sad'), ('ok', 'happy'), ('happy', 'x')");
        string sql = $"SELECT COUNT(*) FROM face g WHERE EXISTS (SELECT 1 FROM face f WHERE {condition})";

        // Act
        string plan = await RowsAsync(session, "EXPLAIN " + sql, '|');
        string rows = await RowsAsync(session, sql);

        // Assert
        plan.ShouldNotContain("KeyedTableScan");
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Changes the bytes that one row returned.
    /// </summary>
    /// <param name="sql">A statement that returns the same bytes for each of five rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should give each run its own bytes")]
    [InlineData("SELECT (SELECT f.y FROM file f WHERE f.k = o.v + 1) FROM ord o")]
    [InlineData("SELECT f.y FROM ord o CROSS JOIN LATERAL (SELECT f.y FROM file f WHERE f.k = o.v + 1) f")]
    [InlineData("SELECT f.y FROM ord o CROSS JOIN LATERAL (SELECT f.y FROM note n JOIN file f ON f.k = n.id WHERE f.k = o.v + 1) f")]
    [InlineData("SELECT f.y FROM ord o CROSS JOIN LATERAL (SELECT f.y FROM note n JOIN file f ON f.k = n.id WHERE n.id = o.v + 1) f")]
    [InlineData("SELECT (SELECT f.y FROM file f WHERE f.k = o.v + 1) AS y FROM ord o ORDER BY y")]
    [InlineData("SELECT COALESCE((SELECT f.y FROM file f WHERE f.k = o.v + 1), X'03') FROM ord o")]
    [InlineData("SELECT (SELECT f.y FROM file f WHERE f.k = o.v + 1) FROM ord o GROUP BY o.id, o.v")]
    [InlineData("SELECT MIN((SELECT f.y FROM file f WHERE f.k = o.v + 1)) OVER (PARTITION BY o.id) FROM ord o")]
    [InlineData("WITH d AS (SELECT (SELECT f.y FROM file f WHERE f.k = o.v + 1) AS y FROM ord o) SELECT y FROM d")]
    public async Task Execute_BinaryValue_ShouldNotShareItsBytes(string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE file (k INT, y BYTEA)");
        await session.ExecuteAsync("INSERT INTO file VALUES (1, X'0102')");
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);

        // Act
        var values = new List<byte[]>();
        await foreach (var row in result.GetRowsAsync()) { values.Add((byte[])row.GetValue(0)!); }
        values[1][0] = 9;

        // Assert
        values.Count.ShouldBe(5);
        values.Count(value => value.SequenceEqual(new byte[] { 1, 2 })).ShouldBe(4);
    }

    /// <summary>
    /// Verifies that values stored outside their row work as keys and as output of kept rows.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - Keyed scan: Should keep rows whose values are stored outside")]
    public async Task Execute_ValueOutsideItsRow_ShouldBeKeyAndOutput()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("keyed-scan", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE page (id INT, s TEXT, y BYTEA)");
        foreach (char letter in "abc") { await session.ExecuteAsync($"INSERT INTO page VALUES ({letter - 'a' + 1}, '{new string(letter, 20_000)}', X'{new string('1', 20_000)}')"); }

        // Act
        string keys = await RowsAsync(session, "SELECT p.id, (SELECT MAX(q.id) FROM page q WHERE q.s = p.s) FROM page p ORDER BY p.id");
        string output = await RowsAsync(session, "SELECT o.id, (SELECT LENGTH(p.s) FROM page p WHERE p.id = o.id + o.v AND p.y IS NOT NULL) FROM ord o ORDER BY o.id");
        string plan = await RowsAsync(session, "EXPLAIN ANALYZE SELECT p.id, (SELECT MAX(q.id) FROM page q WHERE q.s = p.s) FROM page p");

        // Assert
        keys.ShouldBe("1,1;2,2;3,3");
        output.ShouldBe("1,20000;2,20000;3,20000;4,;5,");
        plan.ShouldContain("kept_rows=3");
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE ord (id INT PRIMARY KEY, k INT, d DECIMAL(10, 2), t VARCHAR(20), c CHAR(4), v BIGINT)");
        await session.ExecuteAsync("CREATE TABLE item (id INT, k INT, n DECIMAL(12, 4), t VARCHAR(20), ci TEXT COLLATE case_insensitive, c CHAR(6), v INT)");
        await session.ExecuteAsync("CREATE TABLE note (id INT, item INT, s TEXT)");
        await session.ExecuteAsync("INSERT INTO ord VALUES (1, 10, 10.00, 'a', 'ab', 0), (2, 20, 20.50, 'B', 'b', 0), (3, NULL, NULL, NULL, NULL, 0), " +
            "(4, 10, 10.00, 'a', 'ab', 0), (5, 40, 40.00, 'zz', 'zz', 0)");
        await session.ExecuteAsync("INSERT INTO item VALUES (1, 10, 10.0000, 'a', 'A', 'ab', 5), (2, 20, 20.5000, 'b', 'b', 'b', 6), (3, 10, 10.0000, 'a', 'a', 'ab', 7), " +
            "(4, NULL, NULL, NULL, NULL, NULL, 0), (5, 30, 30.0000, 'c', 'c', 'c', 1), (6, 10, 10.5000, 'A', 'A', 'a', 0)");
        await session.ExecuteAsync("INSERT INTO note VALUES (1, 1, 'x'), (2, 3, 'y'), (3, 2, 'z'), (4, 3, 'w')");
        return session;
    }

    // 100 outer rows and 500 inner ones, five of them with each key, which come in five rounds of 100.
    private static async Task<SqlDatabaseSession> SeedManyAsync(SqlDatabaseEngine engine, bool fullWidth = false)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        database.Catalog.ReadAllColumnsForTest = fullWidth;
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE o (id INT PRIMARY KEY, k INT, one INT)");
        await session.ExecuteAsync("INSERT INTO o SELECT g, g, 1 FROM generate_series(1, 100) AS g");
        await session.ExecuteAsync("CREATE TABLE i (id INT, k INT, one INT, unknown INT, wide TEXT)");
        await session.ExecuteAsync("INSERT INTO i SELECT g, (g - 1) % 100 + 1, 1, NULL, '" + new string('x', 150) + "' || g FROM generate_series(1, 500) AS g");
        await session.ExecuteAsync("CREATE VIEW counts AS SELECT o.id, (SELECT COUNT(*) FROM i WHERE i.k = o.k) AS n FROM o");
        await session.ExecuteAsync("CREATE FUNCTION matches(p INT) RETURNS BIGINT STABLE RETURN (SELECT COUNT(*) FROM i WHERE i.k = p)");
        return session;
    }

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql, char separator = ',', Dictionary<string, object?>? parameters = null)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters);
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
