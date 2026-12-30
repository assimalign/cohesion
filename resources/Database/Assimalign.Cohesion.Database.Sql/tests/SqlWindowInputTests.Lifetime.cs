using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlWindowInputTests
{
    private readonly ITestOutputHelper _output;

    public SqlWindowInputTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Sql] - Window inputs preserve fitting populations at 256 KiB")]
    public async Task ExecuteAsync_WindowInput_ShouldPreserveCapacity()
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT)");
        await session.ExecuteAsync("CREATE TABLE u(k INT)");
        await session.ExecuteAsync("INSERT INTO u VALUES (1)");
        await session.ExecuteAsync("INSERT INTO t SELECT i FROM generate_series(0,849) s(i)");
        (int Count, string Source)[] cases =
        [
            (820, "t WHERE id<820"),
            (400, "(SELECT id FROM t WHERE id<400) d"),
            (285, "(SELECT id,COUNT(*) AS n FROM t WHERE id<285 GROUP BY id) d"),
            (600, "t WHERE id<600 GROUP BY id"),
            (500, "d"),
            (400, "(SELECT DISTINCT id FROM t WHERE id<400) d"),
            (800, "t CROSS JOIN u WHERE id<800"),
        ];

        // Act and assert
        foreach (var (size, source) in cases)
        {
            string prefix = source == "d" ? "WITH d AS (SELECT id FROM t WHERE id<500) " : "";
            string sql = prefix + "SELECT RANK() OVER(ORDER BY id) FROM " + source;
            var result = await ReadAsync(session, sql);
            result.Select(r => r.Single()).ShouldBe(Enumerable.Range(1, size).Select(i => (object?)(long)i), sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Recursive readers retain their own scratch under a window")]
    [InlineData("n+1 FROM r")]
    [InlineData("v.k FROM r CROSS JOIN LATERAL (SELECT r.n+1 AS k) v")]
    [InlineData("(SELECT r.n+1) FROM r")]
    [InlineData("n+ROW_NUMBER() OVER() FROM r")]
    public async Task ExecuteAsync_RecursiveWindow_ShouldFitAtBoundary(string term)
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();

        // Act
        var rows = await ReadAsync(session, $"WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT {term} " +
            "WHERE n<512) SELECT RANK() OVER(ORDER BY n) FROM r");

        // Assert
        rows.Select(r => r.Single()).ShouldBe(Enumerable.Range(1, 512).Select(i => (object?)(long)i));
        SqlWindowMemory.Current.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Each correlated count returns all but its scalar vector")]
    public async Task ExecuteAsync_RejectedWindowRows_ShouldReturnEachChildGrant()
    {
        // Arrange
        SqlStatementMetrics? metrics = null;
        var samples = new List<long>();
        var builder = SqlDatabaseEngine.CreateBuilder("observed");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Functions.Add(SqlScalarFunction.Create("sample_bytes", (long value) =>
        {
            samples.Add(metrics!.HashMemoryBytes);
            return value;
        }));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session);
        try
        {
            SqlStatementMetrics.AfterMemoryReservation = (current, _) => metrics = current;

            // Act
            var rows = await ReadAsync(session, $"SELECT {rank} FROM o WHERE " +
                $"sample_bytes(o.id)>=0 AND sample_bytes({count})>50");

            // Assert
            rows.ShouldBeEmpty();
            samples.Count.ShouldBe(512);
            long scalar = SqlSelectMemory.VectorBytes([32L]);
            for (int i = 0; i < samples.Count; i += 2)
            {
                samples[i].ShouldBe(samples[0]);
                samples[i + 1].ShouldBe(samples[0] + scalar);
            }
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A 50000-row window releases correlated aggregate inputs on the live heap")]
    public async Task ExecuteAsync_CorrelatedAggregate_ShouldBoundLiveHeap()
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_CorrelatedAggregate_ShouldBoundLiveHeap);
            return;
        }

        // Arrange
        int calls = 0;
        long first = 0, last = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("observed");
        builder.Options.StatementMemoryBudget = 128L << 20;
        builder.Functions.Add(SqlScalarFunction.Create("sample_heap", (long value) =>
        {
            if (++calls == 1000) { first = LiveHeap.Read(); }
            if (calls == 50000) { last = LiveHeap.Read(); }
            return value;
        }));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE o(id INT,c INT)");
        await session.ExecuteAsync("CREATE TABLE l(o_id INT)");
        await session.ExecuteAsync("INSERT INTO o SELECT 1,i FROM generate_series(1,50000) s(i)");
        await session.ExecuteAsync("INSERT INTO l SELECT 1 FROM generate_series(1,10) s(i)");

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            $"SELECT {rank} FROM o WHERE sample_heap({count})=10");

        // Assert
        calls.ShouldBe(50000);
        _output.WriteLine($"Live growth over 49,000 rows = {last - first} bytes");
        (last - first).ShouldBeLessThan(16L << 20);
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        int returned = 0;
        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { returned++; }
        returned.ShouldBe(50000);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Window arrays own their payload exactly once")]
    public void RetainValue_Array_ShouldChargePayloadOnce()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var memory = new SqlWindowMemory(metrics, 262144);
        var array = SqlArray.FromParameter(new int[2048]);
        memory.RetainValue(1);
        long before = metrics.HashMemoryBytes;

        // Act
        memory.RetainValue(array);
        memory.RetainValue(array);
        memory.ReleaseValue(array);

        // Assert
        metrics.HashMemoryBytes.ShouldBe(before + array.Size);
        memory.ReleaseValue(array);
        metrics.HashMemoryBytes.ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Idle window ledger gives its arrays back to a second owner")]
    public void Reset_NewWindow_ShouldReturnIdleLedger()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var memory = new SqlWindowMemory(metrics, 262144);
        memory.RetainValue(1);
        memory.Reserve(65536); // The next owner fits even without a peak-driven trim.
        memory.Reset();
        metrics.HashMemoryBytes.ShouldBeGreaterThan(1024);

        // Act and assert
        using (new SqlWindowMemory(metrics, 262144)) { metrics.HashMemoryBytes.ShouldBe(2048); }
        metrics.HashMemoryBytes.ShouldBe(1024);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Each window below another takes only the rows of its own input")]
    public void TakeOutput_NestedWindow_ShouldReturnToOuter()
    {
        // Arrange
        var metrics = new SqlStatementMetrics();
        using var outer = new SqlWindowMemory.Stage(metrics, 262144);
        using var inner = new SqlWindowMemory.Stage(metrics, 262144);
        var outerInput = new List<SqlProjection>();
        var innerInput = new List<SqlProjection>();
        outer.ExpectOutput(outerInput);
        inner.ExpectOutput(innerInput);

        // Act
        var early = SqlWindowMemory.TakeOutput(metrics, outerInput);
        var first = SqlWindowMemory.TakeOutput(metrics, innerInput);
        var again = SqlWindowMemory.TakeOutput(metrics, innerInput);
        var second = SqlWindowMemory.TakeOutput(metrics, outerInput);

        // Assert
        early.ShouldBeNull();
        first.ShouldBeSameAs(inner);
        again.ShouldBeNull();
        second.ShouldBeSameAs(outer);
        metrics.PendingWindowOutput.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A window that starts again prepares no arguments")]
    public void Reset_WhilePreparingArguments_ShouldStartAgain()
    {
        // Arrange
        using var memory = new SqlWindowMemory(new SqlStatementMetrics(), 262144) { PreparingArguments = true };

        // Act
        memory.Reset();

        // Assert
        memory.PreparingArguments.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The values of a subquery stay counted when the window that read them is done")]
    public async Task ExecuteAsync_SubqueryInWindowFilter_ShouldStayCounted()
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedNumbersAsync(session, 500);
        long last = 0;
        try
        {
            SqlStatementMetrics.AfterMemoryReservation = (metrics, _) => last = metrics.HashMemoryBytes;

            // Act: the outer query reads its row after the window has ended.
            var rows = await ReadAsync(session, "SELECT d.n FROM (SELECT COUNT(*) FILTER(WHERE id IN(SELECT id FROM k)) OVER() AS n " +
                "FROM t WHERE id<1) d WHERE d.n=(SELECT 1)");

            // Assert
            rows.Single().ShouldBe([1L]);
            last.ShouldBeGreaterThan(SqlSelectMemory.VectorBytes([.. Enumerable.Range(0, 500).Select(i => (object?)i)]));
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failed window reports the refusing owner and returns the grant")]
    [InlineData("SELECT RANK() OVER(ORDER BY q) FROM l", "CS05079")]
    [InlineData("SELECT q FROM (SELECT o_id,q FROM l ORDER BY q) d", "CS05067")]
    [InlineData("SELECT RANK() OVER(ORDER BY q) FROM (SELECT o_id,q FROM l ORDER BY q) d", "CS05067")]
    public async Task ExecuteAsync_FailedInput_ShouldIdentifyOwner(string sql, string code)
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await SeedAsync(session);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql).AsTask());

        // Assert
        failure.Diagnostics[0].Code.ShouldBe(code);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.PendingWindowOutput.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation while a window reads a correlated child releases all owners")]
    public async Task ExecuteAsync_CancelDuringInput_ShouldReleaseStatement()
    {
        // Arrange
        using var cancel = new CancellationTokenSource();
        var builder = SqlDatabaseEngine.CreateBuilder("cancel");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Options.TempDirectory = _root;
        int calls = 0;
        builder.Functions.Add(SqlScalarFunction.Create("stop_input", (long value) =>
        {
            if (++calls == 128) { cancel.Cancel(); }
            return value;
        }));
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session);

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() => session.ExecuteAsync(
            $"SELECT {rank} FROM o WHERE stop_input({count})>0", cancellationToken: cancel.Token).AsTask());

        // Assert
        calls.ShouldBe(128);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.PendingWindowOutput.ShouldBeNull();
        metrics.ReusableLedger.ShouldBeNull();
        (await ReadAsync(session, $"SELECT {rank} FROM o")).Count.ShouldBe(256);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Window expression frames release each scalar including the last")]
    public async Task BeginWindow_RowChangeAndExit_ShouldReleaseScalar()
    {
        // Arrange
        await using var engine = await CreateAsync(262144, false);
        var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT)");
        var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions).Plan(
            SqlQueryRequest.FromSql("SELECT RANK() OVER(ORDER BY (SELECT t.id)) FROM t").Statement.SqlExpression);
        var query = plan.ShouldBeOfType<SqlCorrelatedSubqueryPlan>().Queries.Single();
        var metrics = new SqlStatementMetrics();
        var frame = SqlSubqueryValues.WithMemory(null, query.ScopeId, [query], true, metrics, 262144);
        using var ledger = new SqlWindowMemory.Stage(metrics, 262144);
        ledger.RetainValue(0);
        long baseline = metrics.HashMemoryBytes;

        // Act and assert
        using (frame.BeginWindow(ledger))
        {
            for (int i = 0; i < 16; i++)
            {
                frame.BeginRow([i]);
                metrics.HashMemoryBytes.ShouldBe(baseline);
                object?[] values = [i];
                ledger.RetainSubquery(query, values);
                frame.Set(query.Slot, values);
                metrics.HashMemoryBytes.ShouldBe(baseline + 80);
            }
        }
        metrics.HashMemoryBytes.ShouldBe(baseline);
        frame.Row.ShouldBeNull();
        frame.TryGet(query.Slot, out _).ShouldBeFalse();
    }
}
