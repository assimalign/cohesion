using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises row demand and execution lifetime for series, SQL set results and VALUES.
/// </summary>
public sealed class SqlTableFunctionExecutionTests
{
    private const long grant = 65536;

    [Theory(DisplayName = "Cohesion Test [Sql] - LIMIT stops before computing an unrepresentable series successor")]
    [InlineData("TIMESTAMP '9999-12-30 00:00:00', TIMESTAMP '9999-12-31 00:00:00', INTERVAL '2 days'")]
    [InlineData("1000000000000000000000000000.0, 1000000000000000000000000001.0, 0.01")]
    public async Task ExecuteAsync_LimitBeforeOverflow_ShouldStopBeforeAdvancing(string arguments)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("series-bound", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string query = $"SELECT * FROM generate_series({arguments})";

        // Act
        var rows = await RowsAsync(session, query + " LIMIT 1", CancellationToken.None);

        // Assert
        object first = arguments.StartsWith("TIMESTAMP", StringComparison.Ordinal)
            ? new DateTime(9999, 12, 30) : 1000000000000000000000000000m;
        rows.ShouldBe([[first]]);
        AssertReleased(session);
        var error = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session, query, CancellationToken.None));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02092");
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - COUNT over a billion integers fits a small statement grant")]
    public async Task ExecuteAsync_CountLargeSeries_ShouldReturnCardinality()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var engine = SqlDatabaseEngine.Create("series-count", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var rows = await RowsAsync(session, "SELECT count(*) FROM generate_series(1, 1000000000)", timeout.Token);

        // Assert
        rows.ShouldBe([[1000000000L]]);
        AssertReleased(session);
        (await RowsAsync(session, "SELECT count(*) FROM generate_series(1,100000) s(i) WHERE i>50000", timeout.Token))
            .ShouldBe([[50000L]]);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LIMIT stops a billion-row series even inside a join")]
    [InlineData("generate_series(1, 1000000000) g(i)")]
    [InlineData("(VALUES (1)) v(n) CROSS JOIN generate_series(1, 1000000000) g(i)")]
    [InlineData("(VALUES (1000000000)) v(n) CROSS JOIN generate_series(1,v.n) g(i)")]
    [InlineData("(VALUES (1000000000)) v(n) LEFT JOIN generate_series(1,v.n) g(i) ON TRUE")]
    public async Task ExecuteAsync_LimitLargeSeries_ShouldStopAtFive(string source)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("series-limit", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var rows = await RowsAsync(session, "SELECT i FROM " + source + " LIMIT 5", timeout.Token);

        // Assert
        rows.ShouldBe([[1], [2], [3], [4], [5]]);
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A volatile projection sees just the requested series rows")]
    public async Task ExecuteAsync_VolatileProjection_ShouldStopAtFive()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SqlDatabaseEngine.CreateBuilder("series-projection");
        builder.Options.StatementMemoryBudget = grant;
        int visits = 0;
        builder.Functions.Add(SqlScalarFunction.Create("visit", (int i) =>
        {
            visits++;
            return i;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var rows = await RowsAsync(session, "SELECT visit(i) FROM generate_series(1,1000000000) s(i) LIMIT 5", timeout.Token);

        // Assert
        visits.ShouldBe(5);
        rows.ShouldBe([[1], [2], [3], [4], [5]]);
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A failed projection stops a billion-row series at the offending row")]
    public async Task ExecuteAsync_ProjectionError_ShouldStopAndReleaseMemory()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("series-error", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => RowsAsync(session,
            "SELECT 1/(i-1) FROM generate_series(1,1000000000) s(i) LIMIT 5", timeout.Token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS02001");
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A selective rescan of an independent series resets ordinality")]
    public async Task ExecuteAsync_SeriesInner_ShouldRescanWithinGrant()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("series-inner", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var rows = await RowsAsync(session, "SELECT tag,i,pos FROM (VALUES (1),(2)) v(tag) " +
            "CROSS JOIN generate_series(20000,1,-1) WITH ORDINALITY g(i,pos) WHERE i=1 ORDER BY tag", timeout.Token);

        // Assert
        rows.ShouldBe([[1, 1, 20000L], [2, 1, 20000L]]);
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A non-spilling sort over a series refuses before exceeding the grant")]
    public async Task ExecuteAsync_OverBudgetSort_ShouldReleaseMemory()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("series-budget", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() =>
            RowsAsync(session, "SELECT n FROM generate_series(1,100000) g(n) ORDER BY n DESC", timeout.Token));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation while scanning a series unwinds the statement")]
    public async Task ExecuteAsync_CancelSeries_ShouldReleaseAndKeepSessionUsable()
    {
        // Arrange
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SqlDatabaseEngine.CreateBuilder("series-cancel");
        builder.Options.StatementMemoryBudget = grant;
        int visits = 0;
        builder.Functions.Add(SqlScalarFunction.Create("cancel_at", (int i) =>
        {
            if (++visits == 1000) { cancel.Cancel(); }
            return i;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(cancel.Token);
        var database = await engine.CreateDatabaseAsync("db", cancel.Token);
        await using var session = await database.CreateSessionAsync(cancel.Token);

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() => RowsAsync(session,
            "SELECT i FROM generate_series(1,1000000000) s(i) WHERE cancel_at(i)<0", cancel.Token));

        // Assert
        visits.ShouldBeGreaterThanOrEqualTo(1000);
        visits.ShouldBeLessThan(100000);
        AssertReleased(session);
        (await RowsAsync(session, "SELECT i FROM generate_series(3,4) s(i)", CancellationToken.None)).ShouldBe([[3], [4]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A volatile SQL table function evaluates its argument and body once per invocation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_VolatileTableFunction_ShouldEvaluateOnce(bool lateral)
    {
        // Arrange
        int arguments = 0;
        int bodies = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("table-function-volatile");
        builder.Functions.Add(SqlScalarFunction.Create("mark_arg", (int _) => ++arguments, SqlFunctionVolatility.Volatile));
        builder.Functions.Add(SqlScalarFunction.Create("mark_body", (int _) => ++bodies, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        const string definition = "CREATE FUNCTION observe(p INT) RETURNS TABLE(a INT,b INT,stamp INT) " +
            "LANGUAGE SQL STRICT VOLATILE BEGIN ATOMIC SELECT p,p,mark_body(p); END";
        (await session.ExecuteAsync(definition, cancellationToken: CancellationToken.None)).Status.ShouldBe(DatabaseResultStatus.Success);
        string query = "SELECT v.id,x.a,x.b,x.stamp,x.stamp FROM (VALUES (1,7),(2,7),(3,NULL)) v(id,n) " +
            "LEFT JOIN observe(mark_arg(" + (lateral ? "v.n" : "7") + ")) x ON TRUE ORDER BY v.id";

        // Act
        await RowsAsync(session, "EXPLAIN " + query, CancellationToken.None);
        arguments.ShouldBe(0);
        bodies.ShouldBe(0);
        var rows = await RowsAsync(session, query, CancellationToken.None);

        // Assert
        arguments.ShouldBe(lateral ? 2 : 1);
        bodies.ShouldBe(arguments);
        if (lateral) { rows.ShouldBe([[1, 1, 1, 1, 1], [2, 2, 2, 2, 2], [3, null, null, null, null]]); }
        else { rows.ShouldBe([[1, 1, 1, 1, 1], [2, 1, 1, 1, 1], [3, 1, 1, 1, 1]]); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - EXPLAIN describes the row source before execution")]
    [InlineData("generate_series(1,5,0) g", "FunctionScan", "generate_series")]
    [InlineData("items(2) x", "FunctionScan", "items")]
    [InlineData("(VALUES (7),(8),(9)) v", "ValuesScan", "VALUES")]
    public async Task ExecuteAsync_ExplainSource_ShouldNameScanAndTarget(string source, string scan, string target)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("source-explain", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE FUNCTION items(p INT) RETURNS SETOF INT LANGUAGE SQL STABLE " +
            "BEGIN ATOMIC SELECT p; END", cancellationToken: CancellationToken.None);

        // Act
        var plan = await RowsAsync(session, "EXPLAIN SELECT * FROM " + source, CancellationToken.None);

        // Assert
        var row = plan.Single(node => Equals(node[2], scan));
        row[3].ShouldBe(target);
        row[7].ShouldBeNull();
        row[6].ShouldBe(scan == "ValuesScan" ? 3L : 1000L);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - EXPLAIN ANALYZE reports rows read from each scan")]
    [InlineData("generate_series(1,1000000000) LIMIT 2", "FunctionScan")]
    [InlineData("(VALUES (1),(2)) v", "ValuesScan")]
    [InlineData("(VALUES (2)) v(n), generate_series(1,n)", "FunctionScan")]
    public async Task ExecuteAsync_AnalyzeSource_ShouldReportDemand(string source, string scan)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("scan-analyze", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var plan = await RowsAsync(session, "EXPLAIN ANALYZE SELECT * FROM " + source, timeout.Token);

        // Assert
        plan.Single(node => Equals(node[2], scan))[7].ShouldBe(2L);
        AssertReleased(session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Pull consumers retain each source's scope and row order")]
    [InlineData("SELECT * FROM (VALUES (1)) CROSS JOIN (VALUES (2))")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT * FROM generate_series(1,1) UNION ALL SELECT CAST(n+1 AS INT) FROM r WHERE n<2) SELECT n, v.column1 FROM r, (VALUES (2)) v WHERE n=1")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT CAST(1 AS INT) UNION ALL SELECT CAST(n+1 AS INT) FROM r WHERE n<2) SELECT n, i FROM r, generate_series(n,2) g(i) WHERE i=2 LIMIT 1")]
    public async Task ExecuteAsync_RowSource_ShouldSupportPullConsumers(string query)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("scan-consumer", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await RowsAsync(session, query, CancellationToken.None);

        // Assert
        rows.ShouldBe([[1, 2]]);
        AssertReleased(session);
    }

    private static void AssertReleased(SqlDatabaseSession session)
    {
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
    }

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: token)).ShouldBeAssignableTo<DatabaseResultSet>(sql);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }
}
