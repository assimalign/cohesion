using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlFunctionPublicationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - A view bound after replacement still uses the calling statement's function generation")]
    public async Task ExecuteAsync_ReplacementBeforeViewPlanning_ShouldIsolateFunctionBindings()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = SqlDatabaseEngine.Create("function-view-gate", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(writer, "CREATE TABLE readings(v INT)");
        await ExecuteAsync(writer, "INSERT INTO readings VALUES(10)");
        await ExecuteAsync(writer, "CREATE FUNCTION fetch_value() RETURNS INT STABLE RETURN (SELECT v FROM readings)");
        await ExecuteAsync(writer, "CREATE VIEW answers AS SELECT fetch_value() AS n");
        const string query = "SELECT n, fetch_value() FROM answers";
        SqlQueryExecutor.BeforePlan = request =>
        {
            if (request.Statement.SqlExpression.Text == query && entered.TrySetResult()) { release.Wait(timeout.Token); }
        };
        var started = DedicatedTestTask.Run(() => RowsAsync(reader, query, timeout.Token), timeout.Token);
        try
        {
            // Act. The reader captured the old overloads before its view could be bound.
            await entered.Task.WaitAsync(timeout.Token);
            await ExecuteAsync(writer, "CREATE OR REPLACE FUNCTION fetch_value() RETURNS INT STABLE RETURN (SELECT v + 1 FROM readings)", timeout.Token);
            (await RowsAsync(writer, query, timeout.Token)).ShouldBe([[11, 11]]);
        }
        finally
        {
            SqlQueryExecutor.BeforePlan = null;
            release.Set();
            await started.WaitAsync(timeout.Token);
        }

        // Assert
        (await started).ShouldBe([[10, 10]]);
        (await RowsAsync(reader, query, timeout.Token)).ShouldBe([[11, 11]]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A running statement retains one function body and snapshot across concurrent publication")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ExecuteAsync_ConcurrentCommit_ShouldNotMixBodyVersionsOrRows(bool replace, bool setReturning)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = SqlDatabaseEngine.CreateBuilder("function-read");
        builder.Functions.Add(SqlScalarFunction.Create("pause_once", (int v) =>
        {
            if (entered.TrySetResult()) { release.Wait(timeout.Token); }
            return v;
        }, SqlFunctionVolatility.Stable));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        await ExecuteAsync(writer, "CREATE TABLE requests(id INT)");
        await ExecuteAsync(writer, "CREATE TABLE readings(k INT, v INT)");
        await ExecuteAsync(writer, "INSERT INTO requests VALUES(1),(2),(3)");
        await ExecuteAsync(writer, "INSERT INTO readings VALUES(1,10),(2,20),(3,30)");
        await ExecuteAsync(writer, "CREATE FUNCTION fetch_reading(p INT) " + Body("v"));
        await using var tx = await reader.BeginTransactionAsync(IsolationLevel.ReadCommitted, timeout.Token);
        string query = setReturning
            ? "SELECT pause_once(x.n),x.n FROM requests,fetch_reading(id) x(n) ORDER BY id"
            : "SELECT pause_once(fetch_reading(id)), fetch_reading(id) FROM requests ORDER BY id";

        string Body(string expression) => setReturning
            ? $"RETURNS SETOF INT LANGUAGE SQL STABLE BEGIN ATOMIC SELECT {expression} FROM readings WHERE k = p; END"
            : $"RETURNS INT STABLE RETURN (SELECT {expression} FROM readings WHERE k = p)";

        // Act
        var started = DedicatedTestTask.Run(() => RowsAsync(reader, query, timeout.Token), timeout.Token);
        try
        {
            // The first invocation has read its row. The next one must still use that image.
            await Task.WhenAny(entered.Task, started).WaitAsync(timeout.Token);
            if (started.IsCompleted) { await started; }
            entered.Task.IsCompleted.ShouldBeTrue();
            await ExecuteAsync(writer, replace
                ? "CREATE OR REPLACE FUNCTION fetch_reading(p INT) " + Body("v + 1")
                : "UPDATE readings SET v = v + 1", timeout.Token);
        }
        finally { release.Set(); await started.WaitAsync(timeout.Token); }

        // Assert
        (await started).ShouldBe([[10, 10], [20, 20], [30, 30]]);
        (await RowsAsync(reader, query, timeout.Token)).ShouldBe([[11, 11], [21, 21], [31, 31]]);
        await tx.CommitAsync(timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - UPDATE SET and multi-row VALUES read earlier statements but never their own changes")]
    public async Task ExecuteAsync_SelfRead_ShouldShareTheStatementSnapshot()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-self-read", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT PRIMARY KEY, x INT)");
        await ExecuteAsync(session, "CREATE FUNCTION next_reading(p INT) RETURNS INT STABLE RETURN (SELECT x + p FROM t ORDER BY x DESC LIMIT 1)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,10)");
        await ExecuteAsync(session, "BEGIN");
        await ExecuteAsync(session, "INSERT INTO t VALUES(2,20)");

        // Act
        await ExecuteAsync(session, "UPDATE t SET x = next_reading(id)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(3,next_reading(3)),(4,next_reading(4))");

        // Assert
        (await RowsAsync(session, "SELECT id,x FROM t ORDER BY id")).ShouldBe([[1, 21], [2, 22], [3, 25], [4, 26]]);
        await ExecuteAsync(session, "ROLLBACK");
        (await RowsAsync(session, "SELECT next_reading(0)")).ShouldBe([[10]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - EXPLAIN leaves scalar calls opaque and STABLE runs once per reached row")]
    public async Task ExecuteAsync_StableConstantCall_ShouldRespectStrictAndExplain()
    {
        // Arrange
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("function-count");
        builder.Functions.Add(SqlScalarFunction.Create("observe_read", (int value) => { calls++; return value; }, SqlFunctionVolatility.Stable));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1),(2),(3)");
        // An uncorrelated child must still execute once per call. Its parameter is deliberately unused.
        await ExecuteAsync(session, "CREATE FUNCTION sample_value(p INT) RETURNS INT STABLE STRICT " +
            "RETURN (SELECT observe_read(id) FROM t WHERE id = 1)");
        const string query = "SELECT sample_value(42), sample_value(NULL) FROM t";

        // Act
        var plan = await RowsAsync(session, "EXPLAIN " + query);
        calls.ShouldBe(0);
        var rows = await RowsAsync(session, query);

        // Assert
        plan.Select(row => row[2]).ShouldBe(new object?[] { "Select", "TableScan" });
        rows.ShouldBe([[1, null], [1, null], [1, null]]);
        calls.ShouldBe(3);
        await RowsAsync(session, "EXPLAIN ANALYZE " + query);
        calls.ShouldBe(6);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation in a function subquery leaves no applied rows or active statement")]
    public async Task ExecuteAsync_CancelInsideBody_ShouldReleaseResources()
    {
        // Arrange
        using var stop = new CancellationTokenSource();
        var probe = new CorrelationCancellationFunction(stop);
        var builder = SqlDatabaseEngine.CreateBuilder("function-cancel");
        builder.Functions.Add(probe);
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(id INT, x INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(1,0),(2,0),(3,0),(4,0)");
        await ExecuteAsync(session, "CREATE FUNCTION checked_value(p INT) RETURNS INT VOLATILE " +
            "RETURN (SELECT id FROM t WHERE id = p AND cancel_third(id))");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.ReadCommitted, CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<OperationCanceledException>(() =>
            ExecuteAsync(session, "UPDATE t SET x = checked_value(id)", stop.Token));

        // Assert
        probe.Calls.ShouldBe(3);
        probe.LastToken.ShouldBe(stop.Token);
        error.CancellationToken.ShouldBe(stop.Token);
        session.LastStatementMetrics.ShouldNotBeNull().HashMemoryBytes.ShouldBe(0);
        transaction.RunningStatements.ShouldBe(0);
        (await RowsAsync(session, "SELECT x FROM t ORDER BY id")).ShouldBe([[0], [0], [0], [0]]);
        await transaction.CommitAsync(CancellationToken.None);
        database.Coordinator.PairedTransactionCount.ShouldBe(0);
        await ExecuteAsync(session, "UPDATE t SET x = checked_value(id)");
        (await RowsAsync(session, "SELECT x FROM t ORDER BY id")).ShouldBe([[1], [2], [3], [4]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The 32-level subquery bound includes SQL function bodies and wrappers")]
    public async Task ExecuteAsync_BodyBelowSubqueries_ShouldChargeEveryLevel()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-subquery-nesting", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE TABLE t(n INT)");
        await ExecuteAsync(session, "INSERT INTO t VALUES(7)");
        await ExecuteAsync(session, "CREATE FUNCTION leaf_read() RETURNS INT STABLE RETURN (SELECT n FROM t)");
        await ExecuteAsync(session, "CREATE FUNCTION wrapped_read() RETURNS INT STABLE RETURN leaf_read()");
        await ExecuteAsync(session, "CREATE VIEW wrapped_view AS SELECT wrapped_read() AS n");
        string query = "SELECT wrapped_read()";
        string throughView = "SELECT n FROM wrapped_view";
        (await RowsAsync(session, throughView)).ShouldBe([[7]]);
        for (int i = 0; i < 31; i++)
        {
            query = $"SELECT ({query})";
            throughView = $"SELECT ({throughView})";
        }

        // Act / Assert
        (await RowsAsync(session, query)).ShouldBe([[7]]);
        await RefuseAsync(session, $"SELECT ({query})", "CK00001");
        (await RowsAsync(session, throughView)).ShouldBe([[7]]);
        await RefuseAsync(session, $"SELECT ({throughView})", "CK00001");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A chain of SQL functions cannot bypass the configured expression limit")]
    public async Task ExecuteAsync_ChainedCalls_ShouldChargeNestedBodies()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("function-expression-nesting", new() { ExpressionNestingLimit = 32 });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await ExecuteAsync(session, "CREATE FUNCTION link_0(p INT) RETURNS INT STABLE RETURN p");
        for (int i = 1; i <= 20; i++)
        {
            await ExecuteAsync(session, $"CREATE FUNCTION link_{i}(p INT) RETURNS INT STABLE RETURN link_{i - 1}(p)");
        }
        string call = "link_20(7)";
        for (int i = 0; i < 15; i++) { call = $"link_0({call})"; }

        // Act / Assert
        (await RowsAsync(session, "SELECT link_20(7)")).ShouldBe([[7]]);
        await RefuseAsync(session, $"SELECT {call}", "CS00006");
    }
}
