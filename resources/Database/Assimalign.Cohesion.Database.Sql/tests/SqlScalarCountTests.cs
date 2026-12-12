using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlScalarCountTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Scalar row counts match recorded PostgreSQL windows")]
    public async Task ExecuteAsync_OracleCounts_ShouldMatchPostgresRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("oracle-counts", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var lines = File.ReadAllLines(CorpusPath());
        foreach (var setup in lines.Where(line => line.StartsWith("# setup\t", StringComparison.Ordinal)))
        {
            (await session.ExecuteAsync(setup[8..], cancellationToken: CancellationToken.None)).Status.ShouldBe(DatabaseResultStatus.Success);
        }
        var cases = lines.Where(line => !line.StartsWith('#')).ToArray();
        cases.Length.ShouldBeGreaterThanOrEqualTo(80);

        // Act / Assert
        foreach (string entry in cases)
        {
            var fields = entry.Split('\t');
            string.Join(',', await ValuesAsync(session, fields[1])).ShouldBe(fields[0], fields[1]);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar count initialization validates the value and names the clause")]
    [InlineData("LIMIT")]
    [InlineData("OFFSET")]
    [InlineData("FETCH")]
    [InlineData("TOP")]
    public async Task ExecuteAsync_InvalidCount_ShouldNameClause(string clause)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("count-types", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        foreach (string query in new[] { "SELECT NULL", "SELECT 1 WHERE FALSE", "SELECT -1", "SELECT 2.5", "SELECT '3'", "SELECT TRUE" })
        {
            string sql = clause switch
            {
                "TOP" => $"SELECT TOP ({query}) 1",
                "FETCH" => $"SELECT 1 FETCH FIRST ({query}) ROWS ONLY",
                _ => $"SELECT 1 {clause} ({query})",
            };
            var error = await Should.ThrowAsync<DatabaseException>(() => ValuesAsync(session, sql));
            error.Diagnostics.First().Code.ShouldBe("CS02018", sql);
            error.Message.ShouldBe($"{clause} requires a non-negative integer.", sql);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0, sql);
        }
        string multiple = clause switch
        {
            "TOP" => "SELECT TOP (SELECT 1 UNION ALL SELECT 2) 1",
            "FETCH" => "SELECT 1 FETCH FIRST (SELECT 1 UNION ALL SELECT 2) ROWS ONLY",
            _ => $"SELECT 1 {clause} (SELECT 1 UNION ALL SELECT 2)",
        };
        var cardinality = await Should.ThrowAsync<DatabaseException>(() => ValuesAsync(session, multiple));
        cardinality.Diagnostics.First().Code.ShouldBe("CS02046");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Scalar counts reject references to enclosing row scopes before execution")]
    [InlineData("SELECT id FROM t LIMIT (SELECT t.id)", "LIMIT")]
    [InlineData("SELECT id FROM t LIMIT (SELECT t.*)", "LIMIT")]
    [InlineData("SELECT (SELECT 1 OFFSET (SELECT p.*)) FROM t p", "OFFSET")]
    [InlineData("SELECT id FROM t OFFSET (SELECT 1 + id)", "OFFSET")]
    [InlineData("SELECT TOP (SELECT t.id FROM t AS b) id FROM t", "TOP")]
    [InlineData("SELECT (SELECT 1 FETCH FIRST (SELECT p.id) ROWS ONLY) FROM t AS p", "FETCH")]
    [InlineData("SELECT (SELECT 1 UNION SELECT 2 LIMIT (SELECT p.id)) FROM t AS p", "LIMIT")]
    public async Task ExecuteAsync_CorrelatedCount_ShouldRefuseBeforeScan(string sql, string clause)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("count-scope", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t (id INT)", cancellationToken: CancellationToken.None);

        // Act / Assert
        foreach (string statement in new[] { "EXPLAIN " + sql, sql })
        {
            var error = await Should.ThrowAsync<DatabaseException>(() => ValuesAsync(session, statement));
            error.Diagnostics.First().Code.ShouldBe("CS01005", statement);
            error.Message.ShouldContain(clause, Case.Sensitive);
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(0);
            session.LastStatementMetrics.IsPlanned.ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A count resolves qualified wildcards against its own FROM items")]
    public async Task ExecuteAsync_CountQualifiedStar_ShouldRetainLocalResolution()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("count-star", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t (id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES (1)", cancellationToken: CancellationToken.None);

        // Act / Assert
        (await ValuesAsync(session, "SELECT id FROM t LIMIT (SELECT t.* FROM t)")).ShouldBe(new[] { "1" });
        var error = await Should.ThrowAsync<DatabaseException>(() => ValuesAsync(session,
            "SELECT id FROM t LIMIT (SELECT missing.* FROM t)"));
        error.Diagnostics.First().Code.ShouldBe("CS01015");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Scalar count subqueries execute once on each relation opening")]
    public async Task ExecuteAsync_ReopenedCount_ShouldConsumeOneSequenceValuePerRelation()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("count-reopen", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t (id INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t VALUES (1),(2),(3)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: CancellationToken.None);

        // Act / Assert
        (await ValuesAsync(session, "SELECT (SELECT b.id FROM t b WHERE b.id <= a.id ORDER BY b.id DESC " +
            "LIMIT (SELECT nextval('s') * 0 + 1)) FROM t a ORDER BY a.id")).ShouldBe(new[] { "1", "2", "3" });
        (await ValuesAsync(session, "SELECT currval('s')")).ShouldBe(new[] { "3" });
        (await ValuesAsync(session, "SELECT id FROM t ORDER BY id LIMIT (SELECT nextval('s'))")).Count.ShouldBe(3);
        (await ValuesAsync(session, "SELECT currval('s')")).ShouldBe(new[] { "4" });

        await session.ExecuteAsync("CREATE SEQUENCE offsets", cancellationToken: CancellationToken.None);
        (await ValuesAsync(session, "SELECT id FROM t ORDER BY id LIMIT (SELECT nextval('offsets')) " +
            "OFFSET (SELECT nextval('offsets'))")).ShouldBe(new[] { "2", "3" });

        await session.ExecuteAsync("INSERT INTO t VALUES (4),(5)", cancellationToken: CancellationToken.None);
        (await ValuesAsync(session, "SELECT id FROM t ORDER BY id LIMIT (3 + nextval('s') - (SELECT nextval('s')))"))
            .ShouldBe(new[] { "1", "2" });
        (await ValuesAsync(session, "SELECT currval('s')")).ShouldBe(new[] { "6" });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - OFFSET faults before the LIMIT subquery executes")]
    public async Task ExecuteAsync_InvalidOffset_ShouldPrecedeLimitEffects()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("count-precedence", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: CancellationToken.None);
        (await ValuesAsync(session, "SELECT nextval('s')")).ShouldBe(new[] { "1" });

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(() => ValuesAsync(session,
            "SELECT 1 LIMIT (SELECT nextval('s')) OFFSET (SELECT -1)"));

        // Assert
        error.Diagnostics.First().Code.ShouldBe("CS02018");
        error.Message.ShouldBe("OFFSET requires a non-negative integer.");
        (await ValuesAsync(session, "SELECT currval('s')")).ShouldBe(new[] { "1" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - EXPLAIN exposes each count subquery without evaluating it")]
    [InlineData("SELECT 1 LIMIT (SELECT 2) OFFSET (SELECT 1)", 2)]
    [InlineData("SELECT 1 UNION ALL SELECT 2 ORDER BY 1 FETCH FIRST (SELECT 1) ROWS ONLY", 1)]
    [InlineData("SELECT TOP (SELECT -1) 2", 1)]
    public async Task ExecuteAsync_ExplainCount_ShouldDescribeChildren(string sql, int children)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("count-explain", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var operators = await ValuesAsync(session, "EXPLAIN " + sql, 2);

        // Assert
        operators.ShouldContain("Subqueries");
        operators.Count(op => op == "Constant").ShouldBe(children + (sql.Contains("UNION") ? 2 : 1));
    }

    private static string CorpusPath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "ScalarCountsPostgres16_15.tsv");

    private static async Task<List<string>> ValuesAsync(SqlDatabaseSession session, string sql, int column = 0)
    {
        var response = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        response.Status.ShouldBe(DatabaseResultStatus.Success, sql + " " + string.Join(' ', response.Diagnostics.Select(d => d.Message)));
        await using var result = response.ShouldBeAssignableTo<DatabaseResultSet>();
        var values = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            values.Add(row.IsNull(column) ? "NULL" : Convert.ToString(row.GetValue(column), CultureInfo.InvariantCulture)!);
        }
        return values;
    }
}
