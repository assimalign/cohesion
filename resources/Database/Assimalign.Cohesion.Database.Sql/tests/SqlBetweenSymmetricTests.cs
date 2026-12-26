using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Tests ranges whose bounds may stand in either order. The expected rows are those of PostgreSQL 16.
/// </summary>
public sealed class SqlBetweenSymmetricTests
{
    // The highest value of b that a row of a sees: 7 for the first row, 3 for the second and NULL for the third.
    private const string highest = "(SELECT MAX(q.c) FROM (SELECT b.i FROM b WHERE a.s >= b.s) q(c))";
    private const string lowest = "(SELECT MIN(q.c) FROM (SELECT b.i FROM b WHERE a.s >= b.s) q(c))";

    /// <summary>
    /// Compares with a subquery that reads the outer row through a derived table.
    /// </summary>
    /// <param name="sql">The query.</param>
    /// <param name="expected">Its rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: a subquery as an operand reads the row it belongs to")]
    [InlineData($"SELECT a.id, a.i BETWEEN SYMMETRIC 1 AND {highest} FROM a ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData($"SELECT a.id, a.i BETWEEN SYMMETRIC {highest} AND 1 FROM a ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData($"SELECT a.id, 6 NOT BETWEEN SYMMETRIC 8 AND {highest} FROM a ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData($"SELECT a.id, {highest} BETWEEN SYMMETRIC 9 AND a.i FROM a ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData($"SELECT a.id, 4 BETWEEN SYMMETRIC {highest} AND {lowest} FROM a ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData($"SELECT a.id FROM a WHERE a.i BETWEEN SYMMETRIC 9 AND {highest} ORDER BY a.id", "2")]
    [InlineData($"SELECT a.id, (SELECT a.i BETWEEN SYMMETRIC 1 AND {highest}) FROM a ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData($"SELECT a.id, (SELECT MAX(x.i) FROM b x WHERE x.i BETWEEN SYMMETRIC 1 AND {highest}) FROM a ORDER BY a.id", "1,7;2,3;3,NULL")]
    [InlineData($"SELECT a.id, l.m FROM a, LATERAL (SELECT a.i BETWEEN SYMMETRIC 1 AND {highest} AS m) l ORDER BY a.id", "1,True;2,False;3,NULL")]
    [InlineData("SELECT a.id, ARRAY[4] BETWEEN SYMMETRIC ARRAY[9] AND ARRAY(SELECT q.c FROM (SELECT b.i FROM b WHERE a.s > b.s) q(c)) " +
        "FROM a ORDER BY a.id", "1,True;2,True;3,True")]
    [InlineData($"SELECT a.id, b.id FROM a JOIN b ON b.i BETWEEN SYMMETRIC a.i AND {highest} ORDER BY a.id, b.id", "1,1;1,2;2,1")]
    [InlineData($"SELECT a.id, COUNT(*) FROM a GROUP BY a.id, a.i, a.s HAVING a.i BETWEEN SYMMETRIC 9 AND {highest} ORDER BY a.id", "2,1")]
    public async Task Execute_SubqueryOperand_ShouldReadItsOwnRow(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Writes with such a subquery in an assigned value, a MERGE condition and a WHERE clause.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: a subquery in UPDATE, MERGE and DELETE reads the row it belongs to")]
    public async Task Write_SubqueryOperand_ShouldReadItsOwnRow()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE w (id INT PRIMARY KEY, x BOOLEAN)");
        await session.ExecuteAsync("INSERT INTO w VALUES (1, NULL), (2, NULL), (3, TRUE)");

        // Act
        await session.ExecuteAsync($"UPDATE w SET x = (SELECT a.i BETWEEN SYMMETRIC 1 AND {highest} FROM a WHERE a.id = w.id)");
        string updated = await RowsAsync(session, "SELECT id, x FROM w ORDER BY id");
        await session.ExecuteAsync($"MERGE INTO w USING a ON w.id = a.id WHEN MATCHED AND a.i BETWEEN SYMMETRIC 9 AND {highest} THEN DELETE " +
            $"WHEN MATCHED THEN UPDATE SET x = a.i NOT BETWEEN SYMMETRIC 1 AND {highest}");
        string merged = await RowsAsync(session, "SELECT id, x FROM w ORDER BY id");
        await session.ExecuteAsync("DELETE FROM w WHERE w.id BETWEEN SYMMETRIC 2 AND (SELECT MIN(q.c) - 3 FROM (SELECT b.i FROM b WHERE b.id >= w.id) q(c))");
        string deleted = await RowsAsync(session, "SELECT id, x FROM w ORDER BY id");

        // Assert
        updated.ShouldBe("1,True;2,False;3,NULL");
        merged.ShouldBe("1,False;3,NULL");
        deleted.ShouldBe("3,NULL");
    }

    /// <summary>
    /// Compares values with both orders of the bounds and with unknown ones.
    /// </summary>
    /// <param name="value">The tested value.</param>
    /// <param name="first">The first bound.</param>
    /// <param name="second">The second bound.</param>
    /// <param name="expected">The result of the predicate and of its negation.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: either bound can be the lower one and an unknown one leaves the result unknown")]
    [InlineData("1", "1", "3", "True,False")]
    [InlineData("3", "3", "1", "True,False")]
    [InlineData("2", "3", "1", "True,False")]
    [InlineData("0", "3", "1", "False,True")]
    [InlineData("4", "1", "3", "False,True")]
    [InlineData("2", "2", "2", "True,False")]
    [InlineData("2", "NULL", "1", "NULL,NULL")]
    [InlineData("2", "3", "NULL", "NULL,NULL")]
    [InlineData("0", "1", "NULL", "NULL,NULL")]
    [InlineData("NULL", "1", "3", "NULL,NULL")]
    [InlineData("2", "NULL", "NULL", "NULL,NULL")]
    [InlineData("'b'", "'c'", "'a'", "True,False")]
    [InlineData("DATE '2026-02-01'", "DATE '2026-03-01'", "TIMESTAMP '2026-01-31 12:00:00'", "True,False")]
    public async Task Execute_EveryOrder_ShouldCompareWithBothBounds(string value, string first, string second, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);

        // Act
        string rows = await RowsAsync(session, $"SELECT v.x BETWEEN SYMMETRIC v.p AND v.q, v.x NOT BETWEEN SYMMETRIC v.p AND v.q " +
            $"FROM (VALUES ({value}, {first}, {second}), (NULL, NULL, NULL)) AS v(x, p, q) LIMIT 1");

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Nests the predicate in its own tested value.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: a nested predicate evaluates each operand once")]
    public async Task Execute_NestedInItself_ShouldEvaluateEachOperandOnce()
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("between-symmetric");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => { calls++; return value; }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        await using var session = await SeedAsync(engine);
        string nested = "observe(id)";
        for (int level = 0; level < 10; level++) { nested = $"CASE WHEN {nested} BETWEEN SYMMETRIC 9 AND 1 THEN 1 ELSE 0 END"; }

        // Act
        string rows = await RowsAsync(session, $"SELECT {nested} FROM a WHERE id = 2");

        // Assert
        rows.ShouldBe("1");
        calls.ShouldBe(1);
    }

    /// <summary>
    /// Reads an indexed column by itself and as a restriction of a joined table.
    /// </summary>
    /// <param name="sql">The query.</param>
    /// <param name="expected">Its rows.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: an index on the tested column loses no row")]
    [InlineData("SELECT n FROM t WHERE n BETWEEN SYMMETRIC 3 AND 1 ORDER BY n", "1;2;3")]
    [InlineData("SELECT n FROM t WHERE n > 0 AND n BETWEEN SYMMETRIC 3 AND 1 ORDER BY n LIMIT 2", "1;2")]
    [InlineData("SELECT t.n, a.i FROM t JOIN a ON a.id = t.n WHERE t.n BETWEEN SYMMETRIC 2 AND 1 ORDER BY t.n", "1,1;2,5")]
    [InlineData("SELECT t.n, a.i FROM a JOIN t ON a.id = t.n AND t.n BETWEEN SYMMETRIC 2 AND 1 ORDER BY t.n", "1,1;2,5")]
    public async Task Execute_IndexedColumn_ShouldLoseNoRow(string sql, string expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE INDEX by_n ON t (n)");

        // Act
        string rows = await RowsAsync(session, sql);

        // Assert
        rows.ShouldBe(expected);
    }

    /// <summary>
    /// Reads the first row above a bound. The index can serve only the ordered form without a filter, and in a
    /// small table a filtered walk of it costs more than a scan.
    /// </summary>
    /// <param name="predicate">The predicate beside the bound.</param>
    /// <param name="path">The access path of the query.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: a range from another predicate is not taken for its bounds")]
    [InlineData("n BETWEEN SYMMETRIC 90 AND 60", "scan")]
    [InlineData("n BETWEEN 60 AND 90", "ordered:by_n:forward")]
    public async Task Execute_RangeBesidePredicate_ShouldKeepThePredicateAsAFilter(string predicate, string path)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync("CREATE TABLE numbers (n INT, x INT)");
        await session.ExecuteAsync("INSERT INTO numbers SELECT g.v, -g.v FROM generate_series(1, 150) AS g(v)");
        await session.ExecuteAsync("CREATE INDEX by_n ON numbers (n)");

        // Act
        string rows = await RowsAsync(session, $"SELECT n, x FROM numbers WHERE n > 0 AND {predicate} ORDER BY n LIMIT 1");

        // Assert
        rows.ShouldBe("60,-60");
        session.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldBe(path);
    }

    /// <summary>
    /// Uses a partial index only when the query has the predicate with the same order of bounds.
    /// </summary>
    /// <param name="predicate">The predicate of the index.</param>
    /// <param name="path">The access path of the query.</param>
    /// <returns>A task representing the test.</returns>
    [Theory(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: a partial index serves the same form of the predicate only")]
    [InlineData("n BETWEEN SYMMETRIC 3 AND 1", "ordered:partial:forward")]
    [InlineData("n BETWEEN 3 AND 1", "scan")]
    public async Task Execute_PartialIndex_ShouldServeTheSameForm(string predicate, string path)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);
        await session.ExecuteAsync($"CREATE INDEX partial ON t (n) WHERE {predicate}");
        const string sql = "SELECT n FROM t WHERE n >= 1 AND n BETWEEN SYMMETRIC 3 AND 1 ORDER BY n";

        // Act
        string rows = await RowsAsync(session, sql);
        string used = session.LastStatementMetrics.ShouldNotBeNull().AccessPath;
        string plan = await RowsAsync(session, "EXPLAIN " + sql);

        // Assert
        rows.ShouldBe("1;2;3");
        used.ShouldBe(path);
        plan.Contains("implied_by=n BETWEEN SYMMETRIC 3 AND 1", StringComparison.Ordinal).ShouldBe(path != "scan");
    }

    /// <summary>
    /// Groups by the predicate, also inside a subquery.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: GROUP BY tells the predicate from an ordered BETWEEN")]
    public async Task Execute_GroupedPredicate_ShouldMatchTheSameFormOnly()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("between-symmetric", new());
        await using var session = await SeedAsync(engine);

        // Act
        string plain = await RowsAsync(session,
            "SELECT n BETWEEN SYMMETRIC 3 AND 1, COUNT(*) FROM t GROUP BY n BETWEEN SYMMETRIC 3 AND 1 ORDER BY 1");
        string nested = await RowsAsync(session,
            "SELECT (SELECT t.n BETWEEN SYMMETRIC 3 AND 1), COUNT(*) FROM t GROUP BY (SELECT t.n BETWEEN SYMMETRIC 3 AND 1) ORDER BY 1");
        var otherPlain = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session,
            "SELECT n BETWEEN SYMMETRIC 3 AND 1, COUNT(*) FROM t GROUP BY n BETWEEN 3 AND 1"));
        var otherNested = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session,
            "SELECT (SELECT t.n BETWEEN SYMMETRIC 3 AND 1), COUNT(*) FROM t GROUP BY (SELECT t.n BETWEEN 3 AND 1)"));

        // Assert
        plain.ShouldBe("NULL,1;False,2;True,3");
        nested.ShouldBe(plain);
        otherPlain.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05017");
        otherNested.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05017");
    }

    /// <summary>
    /// Reopens a database that stores the predicate in a constraint and in a view.
    /// </summary>
    /// <returns>A task representing the test.</returns>
    [Fact(DisplayName = "Cohesion Test [Sql] - BETWEEN SYMMETRIC: a stored CHECK and a stored view keep the predicate as written")]
    public async Task Open_StoredPredicate_ShouldKeepItsForm()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        await using (var engine = SqlDatabaseEngine.Create("between-symmetric", new() { StorageStrategy = storage }))
        {
            await using var session = await SeedAsync(engine);
            await session.ExecuteAsync("CREATE TABLE stored (n INT CHECK (n BETWEEN SYMMETRIC 3 AND 1))");
            await session.ExecuteAsync("CREATE VIEW low AS SELECT n FROM t WHERE n BETWEEN SYMMETRIC 3 AND 1");
        }

        // Act
        await using var reopened = SqlDatabaseEngine.Create("between-symmetric", new() { StorageStrategy = storage.CaptureDurableImages() });
        var database = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await reader.ExecuteAsync("INSERT INTO stored VALUES (1), (2), (NULL)");
        var refused = await Should.ThrowAsync<DatabaseException>(() => reader.ExecuteAsync("INSERT INTO stored VALUES (4)").AsTask());
        string rows = await RowsAsync(reader, "SELECT n FROM low ORDER BY n");
        string check = await RowsAsync(reader, "SELECT CHECK_CLAUSE FROM INFORMATION_SCHEMA.CHECK_CONSTRAINTS");

        // Assert
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03038");
        rows.ShouldBe("1;2;3");
        check.ShouldBe("n BETWEEN SYMMETRIC 3 AND 1");
    }

    private static async Task<SqlDatabaseSession> SeedAsync(SqlDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE a (id INT PRIMARY KEY, i INT, s TEXT)");
        await session.ExecuteAsync("CREATE TABLE b (id INT PRIMARY KEY, i INT, s TEXT)");
        await session.ExecuteAsync("CREATE TABLE t (n INT)");
        await session.ExecuteAsync("INSERT INTO a VALUES (1, 1, 'b'), (2, 5, 'a'), (3, NULL, NULL)");
        await session.ExecuteAsync("INSERT INTO b VALUES (1, 3, 'a'), (2, 7, 'b')");
        await session.ExecuteAsync("INSERT INTO t VALUES (3), (NULL), (2), (4), (1), (0)");
        return session;
    }

    private static async Task<string> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync())
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i) ?? "NULL")));
        }
        return string.Join(';', rows);
    }
}
