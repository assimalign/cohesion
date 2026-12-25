using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A projected call over typed columns keeps an ordered index read. The planner checked each
/// projected call for volatility without the statement's columns, so a call over columns failed to
/// resolve: the statement either failed with CS02080 or lost the index order.
/// </summary>
public sealed class SqlOrderedIndexProjectionTests
{
    private const string Columns = "(id INT{0}, a SMALLINT NOT NULL, b SMALLINT, c TEXT, d NUMERIC(6,2))";
    private const string Values = "(1, 3, NULL, 'x', 1.25), (2, 4, -7, NULL, -2.5), (3, -2, 5, 'Yz', NULL), (4, 6, NULL, NULL, 0), (5, 1, 2, 'w', 9.75)";

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered projection: a call over typed columns keeps the ordered index read")]
    [InlineData("ABS(COALESCE(COALESCE(b, a), 1))")]
    [InlineData("ABS(COALESCE(b, a))")]
    [InlineData("ROUND(COALESCE(d, a))")]
    [InlineData("NULLIF(ABS(COALESCE(b, a)), 4)")]
    [InlineData("ABS(NULLIF(COALESCE(b, a), 4))")]
    [InlineData("ABS(CASE WHEN a > 3 THEN b ELSE a END)")]
    [InlineData("CAST(ABS(COALESCE(b, a)) AS TEXT)")]
    [InlineData("ABS(COALESCE(b, a)) * 2 - a")]
    [InlineData("CONCAT(c, ABS(COALESCE(b, a)))")]
    [InlineData("LEFT(COALESCE(c, 'abcdefg'), ABS(COALESCE(b, a)))")]
    [InlineData("add_one(COALESCE(COALESCE(b, a), 1))")]
    [InlineData("twice(COALESCE(b, a))")]
    public async Task ExecuteAsync_ProjectedCallOverColumns_ShouldKeepOrderedIndexRead(string projection)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("ordered-projection", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateTablesAsync(session);

        foreach (bool reverse in new[] { false, true })
        {
            string tail = " ORDER BY id" + (reverse ? " DESC" : "");
            var expected = await Rows(session, "SELECT id, " + projection + " AS x FROM p" + tail);

            // Act
            var actual = await Rows(session, "SELECT id, " + projection + " AS x FROM t" + tail);

            // Assert
            actual.ShouldBe(expected);
            actual.Length.ShouldBe(5);
            session.LastStatementMetrics!.AccessPath.ShouldBe("ordered:PrimaryKey_t_id_0:" + (reverse ? "backward" : "forward"));
            session.LastStatementMetrics.PeakOrderedRows.ShouldBe(0);
            var plan = await Rows(session, "EXPLAIN SELECT id, " + projection + " AS x FROM t" + tail);
            plan.SelectMany(row => row).ShouldContain("OrderedIndexScan");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered projection: a derived table ordered by its key keeps the ordered index read")]
    public async Task ExecuteAsync_DerivedTableOrderedByKey_ShouldReturnRowsInKeyOrder()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("ordered-derived", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateTablesAsync(session);

        // Act
        var rows = await Rows(session, "SELECT x FROM (SELECT ABS(COALESCE(COALESCE(b, a), 1)) AS x, id FROM t ORDER BY id LIMIT 4) AS d");

        // Assert
        rows.Select(row => row[0]).ShouldBe(new object?[] { 3, 7, 5, 6 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered projection: a ranked text search with LIMIT keeps its top-k read")]
    public async Task ExecuteAsync_RankedTextSearchWithProjectedCall_ShouldKeepTopKRead()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("ordered-text", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE w (id INT, a SMALLINT NOT NULL, b SMALLINT, body TEXT)");
        await Execute(session, "INSERT INTO w VALUES (1, 3, NULL, 'cats'), (4, 4, -7, 'cat cat cat cat'), (2, 5, 2, 'cat cat'), (3, 6, NULL, 'cat cat cat'), (5, 7, 1, NULL)");
        string[] queries =
        [
            "SELECT id, ABS(COALESCE(COALESCE(b, a), 1)) AS x, ts_rank(to_tsvector(body), to_tsquery('cat')) AS r FROM w WHERE to_tsvector(body) @@ to_tsquery('cat') ORDER BY r DESC LIMIT 2",
            "SELECT id, ABS(COALESCE(b, a)) AS x, ts_rank(to_tsvector(body), to_tsquery('cat')) AS r FROM w WHERE to_tsvector(body) @@ to_tsquery('cat') ORDER BY r DESC LIMIT 2",
        ];
        var expected = new object?[queries.Length][][];
        for (int i = 0; i < queries.Length; i++) { expected[i] = await Rows(session, queries[i]); }
        await Execute(session, "CREATE INDEX words ON w USING FULLTEXT (body)");

        for (int i = 0; i < queries.Length; i++)
        {
            // Act
            var actual = await Rows(session, queries[i]);

            // Assert
            actual.ShouldBe(expected[i]);
            actual.Select(row => row[0]).ShouldBe(new object?[] { 4, 3 });
            session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext-top:words");
            (await Rows(session, "EXPLAIN " + queries[i])).SelectMany(row => row).ShouldContain("FullTextTopK");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered projection: a volatile projected call keeps the sort and the ranked scan")]
    public async Task ExecuteAsync_VolatileProjectedCall_ShouldKeepSort()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("ordered-volatile", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateTablesAsync(session);
        await Execute(session, "CREATE TABLE w (id INT, a SMALLINT NOT NULL, b SMALLINT, body TEXT)");
        await Execute(session, "INSERT INTO w VALUES (1, 3, NULL, 'cats'), (4, 4, -7, 'cat cat cat cat'), (2, 5, 2, 'cat cat')");
        await Execute(session, "CREATE INDEX words ON w USING FULLTEXT (body)");

        foreach (string projection in new[] { "jitter(a)", "jitter(COALESCE(b, a))", "ABS(jitter(COALESCE(b, a)))" })
        {
            // Act
            var rows = await Rows(session, "SELECT id, " + projection + " AS x FROM t ORDER BY id");
            string path = session.LastStatementMetrics!.AccessPath;
            var ranked = await Rows(session, "SELECT id, " + projection + " AS x FROM w WHERE to_tsvector(body) @@ to_tsquery('cat') ORDER BY ts_rank(to_tsvector(body), to_tsquery('cat')) DESC LIMIT 2");

            // Assert
            rows.Select(row => row[0]).ShouldBe(new object?[] { 1, 2, 3, 4, 5 });
            path.ShouldBe("scan");
            ranked.Select(row => row[0]).ShouldBe(new object?[] { 4, 2 });
            session.LastStatementMetrics!.AccessPath.ShouldBe("fulltext:words");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered projection: a seek bound over an outer column or a call stays correct")]
    public async Task ExecuteAsync_SeekBoundWithOuterColumnOrCall_ShouldMatchScan()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("ordered-seek", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateTablesAsync(session);

        // Act
        var correlated = await Rows(session, "SELECT o.id, (SELECT s.a FROM t AS s WHERE s.id = ABS(COALESCE(COALESCE(o.b, o.a), 1))) AS v FROM t AS o ORDER BY o.id");
        var immutable = await Rows(session, "SELECT a FROM t WHERE id = add_one(CAST(2 AS INT))");
        string immutablePath = session.LastStatementMetrics!.AccessPath;
        var volatileBound = await Rows(session, "SELECT a FROM t WHERE id = jitter(CAST(3 AS INT))");
        string volatilePath = session.LastStatementMetrics!.AccessPath;

        // Assert
        correlated.Select(row => row[1]).ShouldBe(new object?[] { (short)-2, null, (short)1, null, (short)4 });
        immutable.Select(row => row[0]).ShouldBe(new object?[] { (short)-2 });
        immutablePath.ShouldBe("seek:PrimaryKey_t_id_0");
        volatileBound.Select(row => row[0]).ShouldBe(new object?[] { (short)-2 });
        volatilePath.ShouldBe("scan");
    }

    private static async Task CreateTablesAsync(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE t " + string.Format(System.Globalization.CultureInfo.InvariantCulture, Columns, " PRIMARY KEY"));
        await Execute(session, "CREATE TABLE p " + string.Format(System.Globalization.CultureInfo.InvariantCulture, Columns, " NOT NULL"));
        await Execute(session, "INSERT INTO t VALUES " + Values);
        await Execute(session, "INSERT INTO p VALUES " + Values);
        await Execute(session, "CREATE FUNCTION add_one(x INT) RETURNS INT IMMUTABLE RETURN x + 1");
        await Execute(session, "CREATE FUNCTION twice(x SMALLINT) RETURNS INT IMMUTABLE RETURN x * 2");
        await Execute(session, "CREATE FUNCTION jitter(x INT) RETURNS INT VOLATILE RETURN x");
    }
}
