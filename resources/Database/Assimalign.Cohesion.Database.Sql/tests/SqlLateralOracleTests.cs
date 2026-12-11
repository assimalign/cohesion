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
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>Executes the recorded PostgreSQL lateral corpus under each join-order policy.</summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlLateralOracleTests
{
    private readonly ITestOutputHelper _output;

    public SqlLateralOracleTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LATERAL: recorded PostgreSQL rows and refusal spans survive every join-order policy (#1792)")]
    [InlineData("written")]
    [InlineData("exact")]
    [InlineData("greedy")]
    public async Task ExecuteAsync_RecordedPostgresCorpus_ShouldMatchRowsAndRefusals(string mode)
    {
        // Arrange
        string[] lines = File.ReadAllLines(FixturePath());
        lines[0].ShouldStartWith("# PostgreSQL 16.15 ");
        await using var engine = SqlDatabaseEngine.Create("lateral-oracle", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string line in lines.Where(line => line.StartsWith("# setup\t", StringComparison.Ordinal)))
        {
            var setup = await session.ExecuteAsync(line[8..], cancellationToken: CancellationToken.None);
            setup.Status.ShouldBe(DatabaseResultStatus.Success);
        }
        var differences = new List<string>();
        int comparisons = 0;
        int departures = 0;
        int selected = 0;
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        try
        {
            if (mode != "written")
            {
                SqlPlanExecutor.PreferGreedyJoinSearchForTest = () =>
                {
                    selected++;
                    return mode == "greedy";
                };
            }

            // Act
            foreach (string line in lines.Where(line => !line.StartsWith('#')))
            {
                string[] entry = line.Split('\t');
                string sql = entry[7];
                if (entry[5].Length == 0)
                {
                    (entry[2] == "00000").ShouldBe(entry[3].Length == 0, $"Oracle outcome for case {entry[0]}");
                }
                bool returnedRows = false;
                string? error = null;
                string? span = null;
                string actual = "";
                try
                {
                    var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions)
                        .Plan(SqlQueryRequest.FromSql(sql).Statement.SqlExpression);
                    var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
                    var context = new SqlStatementContext(transaction, database.Coordinator);
                    if (mode != "written") { plan = executor.Cost(plan, context, CancellationToken.None); }
                    var result = await executor.ExecuteAsync(plan, context, CancellationToken.None);
                    if (result is DatabaseResultSet rowSet)
                    {
                        returnedRows = true;
                        await using (rowSet)
                        {
                            var rows = await ReadRowsAsync(rowSet);
                            if (entry[1] != "ordered") { rows.Sort(StringComparer.Ordinal); }
                            actual = string.Join(";", rows);
                        }
                    }
                    else if (result.Status == DatabaseResultStatus.Error)
                    {
                        var diagnostic = result.Diagnostics.First();
                        error = diagnostic.Code;
                        if (diagnostic.Start is int start && diagnostic.End is int end) { span = sql[start..end]; }
                    }
                }
                catch (DatabaseException failure)
                {
                    var diagnostic = failure.Diagnostics.First();
                    error = diagnostic.Code;
                    if (diagnostic.Start is int start && diagnostic.End is int end) { span = sql[start..end]; }
                }
                if ((error ?? "") != entry[3] || error is null && (!returnedRows || actual != entry[6]) ||
                    entry[4].Length != 0 && span != entry[4])
                {
                    differences.Add($"{entry[0]} {mode} {sql}\nPG {entry[2]} [{entry[6]}], expected {entry[3]} [{entry[4]}], got {error} [{span}] [{actual}]");
                }
                if (entry[5].Length != 0) { departures++; }
                comparisons++;
            }
        }
        finally
        {
            SqlPlanExecutor.PreferGreedyJoinSearchForTest = null;
            await database.Coordinator.RollbackAsync(transaction, CancellationToken.None);
        }

        // Assert
        foreach (string difference in differences) { _output.WriteLine(difference); }
        _output.WriteLine($"{mode}: {comparisons} statements, {departures} recorded dialect departures, {differences.Count} differences.");
        comparisons.ShouldBe(229);
        departures.ShouldBe(7);
        if (mode != "written") { selected.ShouldBeGreaterThan(0); }
        differences.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LATERAL: per-group LIMIT agrees with ROW_NUMBER over generated ties and NULLs (#1792)")]
    [InlineData(1792, 1)]
    [InlineData(1793, 2)]
    [InlineData(1794, 4)]
    public async Task ExecuteAsync_TopNPerGroup_ShouldMatchWindowOracle(int seed, int limit)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-window", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var random = new Random(seed);
        string scores = string.Join(',', Enumerable.Range(0, 63).Select(id =>
            $"({id},{id % 7},{(id % 11 == 0 ? "NULL" : random.Next(3).ToString(CultureInfo.InvariantCulture))})"));
        foreach (string sql in new[] { "CREATE TABLE grp(k INT PRIMARY KEY)", "CREATE TABLE sample(id INT PRIMARY KEY,k INT,score INT)",
            "INSERT INTO grp VALUES(0),(1),(2),(3),(4),(5),(6),(7)", "INSERT INTO sample VALUES " + scores })
        { await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None); }
        string lateral = $"SELECT g.k,x.id FROM grp g CROSS JOIN LATERAL (SELECT s.id FROM sample s WHERE s.k=g.k ORDER BY s.score DESC NULLS LAST,s.id LIMIT {limit}) x ORDER BY g.k,x.id";
        string window = $"WITH ranked AS (SELECT s.k,s.id,ROW_NUMBER() OVER (PARTITION BY s.k ORDER BY s.score DESC NULLS LAST,s.id) AS rn FROM sample s) SELECT g.k,r.id FROM grp g JOIN ranked r ON g.k=r.k WHERE r.rn<={limit} ORDER BY g.k,r.id";

        // Act
        await using var reference = (DatabaseResultSet)await session.ExecuteAsync(window, cancellationToken: CancellationToken.None);
        var expected = await ReadRowsAsync(reference);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(lateral, cancellationToken: CancellationToken.None);

        // Assert
        expected.Count.ShouldBe(7 * limit);
        (await ReadRowsAsync(result)).ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LATERAL: a recursive input stops producing at an outer LIMIT (#1792)")]
    [InlineData("q CROSS JOIN LATERAL (SELECT q.n) x")]
    [InlineData("q LEFT JOIN ((SELECT 0 AS k) h CROSS JOIN LATERAL (SELECT h.k+q.n AS n) x) ON TRUE")]
    [InlineData("q, ((SELECT -1 AS n) a FULL JOIN LATERAL (SELECT q.n AS n) x ON a.n=x.n) WHERE x.n IS NOT NULL")]
    public async Task ExecuteAsync_LimitedRecursiveOuter_ShouldStopBeforeNextIterationError(string from)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("lateral-recursive", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string sql = "WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL " +
            "SELECT CASE WHEN n=4 THEN 1/(n-4) ELSE n+1 END FROM q WHERE n<6) " +
            $"SELECT x.n FROM {from} LIMIT 3";

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

        // Assert
        (await ReadRowsAsync(result)).ShouldBe(new[] { "1", "2", "3" });
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LATERAL: an independent scalar child retains one value across body rescans (#1792)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_IndependentScalarInLateralBody_ShouldEvaluateOnce(bool recursive)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("lateral-independent-scalar");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int _) => ++calls, SqlFunctionVolatility.Volatile));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string source = recursive ? "WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM q WHERE n<3) "
            : "WITH q(n) AS (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3) ";
        string sql = source + "SELECT q.n,x.r FROM q CROSS JOIN LATERAL (SELECT (SELECT observe(1)) AS r WHERE q.n>0) x ORDER BY q.n";

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

        // Assert
        (await ReadRowsAsync(result)).ShouldBe(new[] { "1,1", "2,1", "3,1" });
        calls.ShouldBe(1);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LATERAL: a subtree evaluates once for each binding that supplies its parameter (#1792)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_IndependentJoinInsideLateralSubtree_ShouldPreserveVolatileCounts(bool recursive)
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("lateral-subtree-count");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (long _) => ++calls, SqlFunctionVolatility.Volatile));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string source = recursive ? "WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM q WHERE n<2) "
            : "WITH q(n) AS (SELECT 1 UNION ALL SELECT 2) ";
        string query = source + "SELECT q.n,x.r FROM q, ((SELECT 1 AS k UNION ALL SELECT 2 UNION ALL SELECT 3) s " +
            "CROSS JOIN LATERAL (SELECT observe(q.n) AS r) x) ORDER BY q.n";

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: CancellationToken.None);

        // Assert
        (await ReadRowsAsync(result)).ShouldBe(new[] { "1,1", "1,1", "1,1", "2,2", "2,2", "2,2" });
        calls.ShouldBe(2);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LATERAL: a recursive term shares its independent slot across working frontiers (#1792)")]
    public async Task ExecuteAsync_IndependentScalarInRecursiveTerm_ShouldRetainOneValueAcrossIterations()
    {
        // Arrange
        const long grant = 65536;
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("lateral-recursive-frontier");
        builder.Options.StatementMemoryBudget = grant;
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int _) => ++calls, SqlFunctionVolatility.Volatile));
        await using var engine = builder.Build();
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string query = "WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT q.n+x.delta FROM q " +
            "CROSS JOIN LATERAL (SELECT r.delta FROM (SELECT (SELECT observe(1)) AS delta WHERE q.n<48) r) x) " +
            "SELECT n FROM q WHERE n=48";
        var liveAtEntry = new List<long>();
        try
        {
            SqlPlanExecutor.SkipLateralReservation = (site, metrics) =>
            {
                if (site == "frame") { liveAtEntry.Add(metrics.HashMemoryBytes); }
                return false;
            };

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, cancellationToken: CancellationToken.None);

            // Assert
            (await ReadRowsAsync(result)).ShouldBe(new[] { "48" });
        }
        finally { SqlPlanExecutor.SkipLateralReservation = null; }
        calls.ShouldBe(1);
        liveAtEntry.Count.ShouldBe(48);
        // After startup, each one-row frontier has the same working set. The final
        // iteration also owns the delivered row from the outer SELECT.
        liveAtEntry.Skip(4).Take(43).Distinct().Count().ShouldBe(1);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
        session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    internal static async Task AssertDependencyOrderAsync(int preceding)
    {
        await using var engine = SqlDatabaseEngine.Create("lateral-order", new());
        var database = await engine.CreateDatabaseAsync("app", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY)", cancellationToken: CancellationToken.None);
        string from = string.Join(" CROSS JOIN ", Enumerable.Range(0, preceding).Select(i => $"t r{i}"));
        string query = $"SELECT x.n FROM {from} CROSS JOIN LATERAL (SELECT r0.id+r{preceding - 1}.id AS n) x CROSS JOIN t tail";
        var written = new SqlPlanner(database.Catalog, null).Plan(SqlQueryRequest.FromSql(query).Statement.SqlExpression);
        var transaction = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        try
        {
            var executor = new SqlPlanExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
            var costed = executor.Cost(written, new(transaction, database.Coordinator), CancellationToken.None);
            foreach (var plan in new[] { written, costed })
            {
                var join = plan.ShouldBeOfType<SqlJoinPlan>();
                join.Tree.ShouldNotBeNull().Leaves().ShouldBe(Enumerable.Range(0, preceding + 2));
                join.Bindings[preceding].Source.Derived.ShouldBeOfType<SqlLateralRelation>().OuterColumns
                    .ShouldBe([join.Bindings[0].Offset, join.Bindings[preceding - 1].Offset]);
            }
        }
        finally { await database.Coordinator.RollbackAsync(transaction, CancellationToken.None); }
    }

    private static string FixturePath([CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", "LateralPostgres16_15.tsv");

    private static async Task<List<string>> ReadRowsAsync(DatabaseResultSet result)
    {
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(string.Join(',', Enumerable.Range(0, row.FieldCount).Select(i =>
                row.IsNull(i) ? "NULL" : Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture))));
        }
        return rows;
    }
}
