using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed partial class SqlInsertSelectStreamingTests
{
    // Captured on the pre-#1880 Release build with and without the extra target read.
    // Each triple is the identity, sequence default and projected value in delivery order.
    private const string scan = "1,10,2|2,11,1|3,12,3";

    [Theory(DisplayName = "Cohesion Test [Sql] - Small and large INSERT batches preserve the archived order, counts and effects (#1880)")]
    [InlineData("SELECT i FROM src WHERE #", scan)]
    [InlineData("SELECT i FROM src WHERE i>1 AND #", "1,10,2|2,11,3")]
    [InlineData("SELECT a.i FROM src a JOIN src b ON a.i=b.i WHERE #", scan)]
    [InlineData("SELECT MAX(i) FROM src WHERE # GROUP BY k", "1,10,2|2,11,3")]
    [InlineData("SELECT DISTINCT k FROM src WHERE #", "1,10,1|2,11,2")]
    [InlineData("SELECT i FROM src WHERE # ORDER BY i DESC LIMIT 2 OFFSET 1", "1,10,2|2,11,1")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY i) FROM src WHERE #", scan)]
    [InlineData("SELECT i FROM src WHERE # UNION ALL SELECT 4", scan + "|4,13,4")]
    [InlineData("SELECT i FROM (VALUES(2),(1),(3)) AS q(i) WHERE #", scan)]
    [InlineData("SELECT i FROM generate_series(1,3) AS q(i) WHERE #", "1,10,1|2,11,2|3,12,3")]
    [InlineData("WITH RECURSIVE q(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM q WHERE i<3) SELECT i FROM q WHERE #", "1,10,1|2,11,2|3,12,3")]
    [InlineData("SELECT q.v FROM src s CROSS JOIN LATERAL (SELECT s.i+10 AS v) q WHERE #", "1,10,12|2,11,11|3,12,13")]
    [InlineData("SELECT nextval('seq') FROM src WHERE #", "1,13,10|2,14,11|3,15,12")]
    public async Task ExecuteAsync_BothInsertPaths_ShouldMatchArchive(string query, string expected)
    {
        foreach (long budget in new[] { 4096L, 67108864L })
        {
            foreach (bool self in new[] { false, true })
            {
                // Arrange
                await using var engine = SqlDatabaseEngine.Create("insert-corpus", new() { StatementMemoryBudget = budget });
                await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
                await SetupAsync(session, "CREATE TABLE src(i INT,k INT)", "INSERT INTO src VALUES(2,1),(1,1),(3,2)",
                    "CREATE SEQUENCE seq START 10", "CREATE TABLE dst(id INT GENERATED ALWAYS AS IDENTITY,n BIGINT DEFAULT nextval('seq'),v BIGINT)");
                var source = query.Replace("#", self ? "NOT EXISTS (SELECT 1 FROM dst WHERE id<0)" : "TRUE");
                int batches = 0;
                SqlPlanExecutor.AfterInsertApplied = () => batches++;

                // Act
                var returned = new List<string>();
                try
                {
                    await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                        $"INSERT INTO dst(v) {source} RETURNING id,n,v", cancellationToken: CancellationToken.None);
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                    { returned.Add($"{row.GetValue(0)},{row.GetValue(1)},{row.GetValue(2)}"); }
                    result.Status.ShouldBe(DatabaseResultStatus.Success);
                    result.Diagnostics.ShouldBeEmpty();
                    result.AffectedCount.ShouldBe(returned.Count);
                }
                finally { SqlPlanExecutor.AfterInsertApplied = null; }

                // Assert
                batches.ShouldBe(budget == 4096 ? returned.Count : 1, source);
                string.Join('|', returned).ShouldBe(expected);
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                var stored = await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT id,n,v FROM dst ORDER BY id");
                string.Join('|', stored.Select(row => string.Join(',', row))).ShouldBe(expected);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Only source dependencies prevent a lazy INSERT scan (#1880)")]
    [InlineData("SELECT k FROM dst")]
    [InlineData("SELECT k FROM v", "CREATE VIEW v AS SELECT k FROM dst")]
    [InlineData("SELECT k FROM w", "CREATE VIEW v AS SELECT k FROM dst", "CREATE VIEW w AS SELECT k FROM v")]
    [InlineData("WITH q AS (SELECT k FROM dst), r AS (SELECT k FROM q) SELECT k FROM r")]
    [InlineData("SELECT k FROM (SELECT k FROM dst) q")]
    [InlineData("SELECT (SELECT k FROM dst)")]
    [InlineData("SELECT k FROM src WHERE EXISTS (SELECT 1 FROM dst)")]
    [InlineData("SELECT q.v FROM src s CROSS JOIN LATERAL (SELECT k+s.k AS v FROM dst) q")]
    [InlineData("SELECT k FROM src UNION ALL SELECT k FROM dst")]
    [InlineData("SELECT * FROM lookup_rows()", "CREATE FUNCTION lookup_rows() RETURNS SETOF INT LANGUAGE SQL STABLE BEGIN ATOMIC SELECT k FROM dst; END")]
    [InlineData("SELECT probe(k) FROM src")]
    [InlineData("SELECT k FROM src WHERE probe(k)>0")]
    [InlineData("SELECT aggregate_probe(k) FROM src")]
    [InlineData("SELECT CAST(k>0 AS INT) FROM src")]
    [InlineData("SELECT k>0 FROM src")]
    [InlineData("SELECT k FROM src ON CONFLICT (k) DO UPDATE SET k=EXCLUDED.k", "CREATE TABLE dst(k INT PRIMARY KEY)")]
    [InlineData("SELECT probe(1)")]
    [InlineData("SELECT k FROM src", "CREATE TABLE dst(k INT, d INT DEFAULT probe(1))")]
    [InlineData("SELECT k FROM src", "CREATE TABLE dst(k INT, d INT GENERATED ALWAYS AS (probe(k)) STORED)")]
    [InlineData("SELECT k FROM src", "CREATE TABLE dst(k INT, CHECK(probe(k)>0))")]
    [InlineData("SELECT k FROM src", "CREATE TABLE dst(k guarded)")]
    [InlineData("SELECT k FROM src", "CREATE DOMAIN positive AS INT CHECK(probe(VALUE)>0)", "CREATE TABLE dst(k positive)")]
    [InlineData("SELECT k FROM src RETURNING probe(k)")]
    public async Task ExecuteAsync_TargetDependency_ShouldMaterialize(string source, params string[] setup)
    {
        // Arrange / Act
        var single = await RunAsync(67108864);
        var batched = await RunAsync(4096);

        // Assert
        batched.ShouldBe(single);

        async Task<int[][]> RunAsync(long budget)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("insert-dependencies");
            builder.Options.StatementMemoryBudget = budget;
            builder.Functions.Add(SqlScalarFunction.Create("probe", static (int value) => value, SqlFunctionVolatility.Immutable));
            builder.Functions.Add(SqlAggregateFunction.Create<int, int, int>("aggregate_probe", static () => 0,
                static (sum, value) => sum + value, static sum => sum));
            builder.Types.AddCast(SqlCast.Create<bool, int>(SqlType.Boolean, SqlType.Integer,
                static value => value ? 1 : 0, SqlCastContext.Assignment));
            builder.Types.Add(SqlType.CreateDomain("guarded", SqlType.Integer,
                SqlScalarFunction.Create("guard", static (int value) => value > 0, SqlFunctionVolatility.Immutable)));
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SetupAsync(session, "CREATE TABLE src(k INT)", "INSERT INTO src VALUES(1)");
            if (!setup.Any(s => s.StartsWith("CREATE TABLE dst", StringComparison.Ordinal)))
            { await SetupAsync(session, "CREATE TABLE dst(k INT)"); }
            await SetupAsync(session, setup);
            await SetupAsync(session, "INSERT INTO dst(k) VALUES(2)");

            // A second row distinguishes a live scan from a snapshot drained before the first write.
            await SetupAsync(session, "INSERT INTO src VALUES(3)");
            bool targetDefinition = source == "SELECT k FROM src";
            await AssertPathAsync(session, "INSERT INTO dst(k) " + source, stream: targetDefinition);
            return await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT k FROM dst ORDER BY k");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - ON CONFLICT reads its source lazily unless an update moves a unique key")]
    [InlineData("ON CONFLICT DO NOTHING", true)]
    [InlineData("ON CONFLICT (k) DO UPDATE SET d=EXCLUDED.d", true)]
    [InlineData("ON CONFLICT (k) DO UPDATE SET d=dst.d+1 WHERE dst.d<5 RETURNING k", true)]
    [InlineData("ON CONFLICT (k) DO UPDATE SET k=EXCLUDED.k", false)]
    public async Task ExecuteAsync_OnConflict_ShouldStreamUnlessItMovesAKey(string conflict, bool stream)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("insert-conflict", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE src(k INT,d INT)", "INSERT INTO src VALUES(1,1),(2,2)",
            "CREATE TABLE dst(k INT PRIMARY KEY,d INT)", "INSERT INTO dst VALUES(2,0)");

        // Act and assert
        await AssertPathAsync(session, "INSERT INTO dst SELECT k,d FROM src " + conflict, stream);
        (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT k FROM dst ORDER BY k")).ShouldBe(new int[][] { [1], [2] });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Nested SQL scalar bodies carry their read dependencies (#1880)")]
    public async Task ExecuteAsync_SqlFunctionReadingTarget_ShouldMaterialize()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("insert-callee", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(k INT)", "INSERT INTO dst VALUES(7)",
            "CREATE FUNCTION lookup_k() RETURNS INT STABLE RETURN (SELECT k FROM dst)",
            "CREATE FUNCTION wrapper() RETURNS INT STABLE RETURN lookup_k()+1");

        // Act and assert
        await AssertPathAsync(session, "INSERT INTO dst SELECT wrapper()", stream: false);
        (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT k FROM dst ORDER BY k")).ShouldBe(new int[][] { [7], [8] });
        await SetupAsync(session, "TRUNCATE TABLE dst", "INSERT INTO dst VALUES(9)");
        await AssertPathAsync(session, "INSERT INTO dst SELECT wrapper()", stream: false);
        (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT k FROM dst ORDER BY k")).ShouldBe(new int[][] { [9], [10] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Replacing a warmed view or function changes the next INSERT plan (#1880)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ReplacedDependency_ShouldRebindSource(bool function)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("insert-rebind", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        string definition = function ? "FUNCTION lookup_k() RETURNS INT STABLE RETURN (SELECT MAX(k) FROM " : "VIEW v AS SELECT k FROM ";
        string sql = function ? "INSERT INTO dst SELECT lookup_k()" : "INSERT INTO dst SELECT k FROM v";
        await SetupAsync(session, "CREATE TABLE src(k INT)", "INSERT INTO src VALUES(7)", "CREATE TABLE dst(k INT)",
            "CREATE " + definition + (function ? "src)" : "src"));
        await AssertPathAsync(session, sql, stream: true);
        await AssertPathAsync(session, sql, stream: true);

        // Act
        await SetupAsync(session, "CREATE OR REPLACE " + definition + (function ? "dst)" : "dst"));

        // Assert
        await AssertPathAsync(session, sql, stream: false);
        (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT k FROM dst")).Length.ShouldBe(function ? 3 : 4);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Shadowed and unused relations do not block a safe source (#1880)")]
    public async Task ExecuteAsync_UnreachedReads_ShouldStream()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("insert-shadow", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SetupAsync(session, "CREATE TABLE dst(k INT)", "INSERT INTO dst VALUES(2)");

        // Act and assert
        await AssertPathAsync(session, "WITH unused AS (SELECT k FROM dbo.dst), dst AS (SELECT 3 AS k) INSERT INTO dst SELECT k FROM dst", stream: true);
        await AssertPathAsync(session, "INSERT INTO dst SELECT k+10 FROM dst", stream: false);
        (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT k FROM dst ORDER BY k")).ShouldBe(new int[][] { [2], [3], [12], [13] });
    }

    private static async Task AssertPathAsync(SqlDatabaseSession session, string sql, bool stream)
    {
        SqlInsertSelectPlan? bound = null;
        SqlQueryExecutor.AfterPlan = (_, plan) => bound = (SqlInsertSelectPlan)SqlPlanExecutor.StatementInput(
            plan is SqlSequenceScopePlan sequence ? sequence.Input : plan);
        try
        {
            var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
            if (result is DatabaseResultSet returned) { await returned.DisposeAsync(); }
            result.AffectedCount.ShouldBeGreaterThan(0, sql);
            bound.ShouldNotBeNull().StreamSource.ShouldBe(stream, sql);
        }
        finally
        {
            SqlQueryExecutor.AfterPlan = null;
        }
    }

    private static async Task SetupAsync(SqlDatabaseSession session, params string[] statements)
    {
        foreach (string sql in statements)
        { (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None)).Status.ShouldBe(DatabaseResultStatus.Success, sql); }
    }
}
