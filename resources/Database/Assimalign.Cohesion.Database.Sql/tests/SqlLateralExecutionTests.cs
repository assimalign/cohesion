using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlLateralExecutionTests
{
    private const string Query = "SELECT a.id,d.x FROM a CROSS JOIN LATERAL (SELECT a.id + 10 AS x) d";

    [Fact(DisplayName = "Cohesion Test [Sql] - LATERAL view persists canonical text and reopens with the same results")]
    public async Task OpenAsync_LateralView_ShouldRestoreCanonicalQuery()
    {
        string directory = Path.Combine(Path.GetTempPath(), "sql-lateral-view-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("views", new() { RootPath = directory }))
            {
                var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
                await using var session = await database.CreateSessionAsync(CancellationToken.None);
                await Seed(session);
                await Execute(session, "CREATE VIEW v AS " + Query);
                database.Catalog.Views.Single().Definition.ShouldContain("LATERAL (SELECT", Case.Sensitive);
            }
            await using var reopened = SqlDatabaseEngine.Create("views", new() { RootPath = directory });
            var restored = await reopened.OpenDatabaseAsync("db", CancellationToken.None);
            await using var reader = await restored.CreateSessionAsync(CancellationToken.None);
            restored.Catalog.Views.Single().Definition.ShouldContain("LATERAL (SELECT", Case.Sensitive);
            (await Rows(reader, "SELECT x FROM v ORDER BY id")).Select(row => row[0]).ShouldBe(new object?[] { 11, 12, 13 });
        }
        finally { if (Directory.Exists(directory)) { Directory.Delete(directory, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LATERAL delivers a SELECT source to CTAS and INSERT")]
    public async Task ExecuteAsync_LateralWriteSources_ShouldDeliverEveryRow()
    {
        await using var engine = SqlDatabaseEngine.Create("writes", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Seed(session);
        await Execute(session, "CREATE TABLE copied AS " + Query);
        await Execute(session, "INSERT INTO copied " + Query);
        (await Rows(session, "SELECT id,x FROM copied ORDER BY id,x")).Select(row => row[1])
            .ShouldBe(new object?[] { 11, 11, 12, 12, 13, 13 });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - LateralLoop counts body executions and pre-ON rows while EXPLAIN reads no values")]
    public async Task ExplainAsync_VolatileLateralBody_ShouldCountOnlyActualExecutions()
    {
        int calls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("volatile");
        builder.Functions.Add(SqlScalarFunction.Create("observe", (int value) => { calls++; return value; }));
        await using var engine = await builder.BuildAsync();
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Seed(session);
        const string sql = "SELECT a.id,d.x FROM a LEFT JOIN LATERAL (SELECT observe(a.id) AS x WHERE a.id < 3) d ON d.x = 1";
        var explained = await Rows(session, "EXPLAIN " + sql);
        explained.Any(row => Equals(row[2], "LateralLoop") && row.OfType<string>().Any(value => value.Contains("a.id", StringComparison.Ordinal))).ShouldBeTrue();
        calls.ShouldBe(0);
        var analyzed = await Rows(session, "EXPLAIN ANALYZE " + sql);
        analyzed.SelectMany(row => row.OfType<string>()).Any(value => value.Contains("executions=3; rows=2", StringComparison.Ordinal)).ShouldBeTrue();
        calls.ShouldBe(2);
        (await Rows(session, sql + " ORDER BY a.id")).Select(row => row[1]).ShouldBe(new object?[] { 1, null, null });
        calls.ShouldBe(4);
        (await Rows(session, "SELECT d.x FROM a, LATERAL (SELECT observe(9) AS x) d")).Count.ShouldBe(3);
        calls.ShouldBe(5);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - LATERAL reservations refuse at the grant and each skipped charge changes the outcome")]
    [InlineData("cache-frame", false)]
    [InlineData("frame", false)]
    [InlineData("body-result", false)]
    [InlineData("inner", false)]
    [InlineData("joined", false)]
    [InlineData("cache-frame", true)]
    [InlineData("frame", true)]
    [InlineData("body-result", true)]
    [InlineData("inner", true)]
    [InlineData("joined", true)]
    [InlineData("joined", false, true)]
    public async Task ExecuteAsync_LateralReservation_ShouldDetectMissingCharge(string owner, bool insert, bool recursive = false)
    {
        const long grant = 65536;
        await using var engine = SqlDatabaseEngine.Create("budget", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Seed(session);
        await Execute(session, "CREATE TABLE copied(id INT,x INT)");
        string sql = recursive
            ? "WITH RECURSIVE q(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM q WHERE n<2) " +
              "SELECT x.r FROM q, ((SELECT 1 AS k UNION ALL SELECT 2) s CROSS JOIN LATERAL (SELECT q.n AS r) x)"
            : insert ? "INSERT INTO copied " + Query : Query;
        foreach (bool skip in new[] { false, true })
        {
            bool fired = false, admitted = false;
            long held = 0;
            SqlStatementMetrics? charged = null;
            try
            {
                SqlPlanExecutor.SkipLateralReservation = (site, metrics) =>
                {
                    if (site == owner && !fired)
                    {
                        fired = true;
                        charged = metrics;
                        held = grant - metrics.HashMemoryBytes;
                        metrics.ReservePlainSelectMemory(held, grant);
                        return skip;
                    }
                    if (site == owner + ".admitted" && held != 0)
                    {
                        admitted = true;
                        metrics.ReleasePlainSelectMemory(held);
                        held = 0;
                    }
                    return false;
                };
                if (skip) { await Execute(session, sql); }
                else
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await Execute(session, sql));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
                }
            }
            finally
            {
                SqlPlanExecutor.SkipLateralReservation = null;
                charged?.ReleasePlainSelectMemory(held);
            }
            fired.ShouldBeTrue();
            admitted.ShouldBe(skip);
            AssertReleased(session, grant);
        }
        if (insert) { (await Rows(session, "SELECT COUNT(*) FROM copied")).Single()[0].ShouldBe(3L); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A lateral SELECT fits its measured grant and refuses one byte below it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_LateralGrantBoundary_ShouldReleaseOnBothSides(bool insert)
    {
        long peak = await Run(65536, true);
        if (insert)
        {
            // A wide grant holds several rows beside the active lateral input.
            // At the boundary INSERT flushes a batch after each row.
            long single = await Run(peak, true);
            single.ShouldBeLessThan(peak);
            peak = single;
        }
        (await Run(peak, true)).ShouldBe(peak);
        await Run(peak - 1, false);

        async Task<long> Run(long grant, bool fits)
        {
            await using var engine = SqlDatabaseEngine.Create("boundary", new() { StatementMemoryBudget = grant });
            TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await Seed(session);
            await Execute(session, "CREATE TABLE copied(id INT,x INT)");
            string sql = insert ? "INSERT INTO copied " + Query : Query;
            if (fits) { await Execute(session, sql); }
            else
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await Execute(session, sql));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            }
            AssertReleased(session, grant);
            return session.LastStatementMetrics!.PeakHashMemoryBytes;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A canceled or failing lateral body releases every live frame and row buffer")]
    public async Task ExecuteAsync_InterruptedLateralLoop_ShouldReleaseStatementMemory()
    {
        const long grant = 65536;
        await using var engine = SqlDatabaseEngine.Create("unwind", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Seed(session);
        using var cancel = new CancellationTokenSource();
        int frames = 0;
        try
        {
            SqlPlanExecutor.SkipLateralReservation = (site, _) =>
            {
                if (site == "frame.admitted" && ++frames == 2) { cancel.Cancel(); }
                return false;
            };
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync(Query, cancellationToken: cancel.Token));
        }
        finally { SqlPlanExecutor.SkipLateralReservation = null; }
        frames.ShouldBe(2);
        AssertReleased(session, grant);
        await Should.ThrowAsync<DatabaseException>(async () => await Execute(session,
            "SELECT d.x FROM a, LATERAL (SELECT 10 / (2 - a.id) AS x) d"));
        AssertReleased(session, grant);
        (await Rows(session, Query)).Count.ShouldBe(3);
        AssertReleased(session, grant);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A lateral inner result releases its grant before the next outer row")]
    public async Task ExecuteAsync_RejectedLateralPairs_ShouldRestoreGrantBetweenRows()
    {
        const long grant = 65536;
        await using var engine = SqlDatabaseEngine.Create("release", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Seed(session);
        var live = new List<long>();
        try
        {
            SqlPlanExecutor.SkipLateralReservation = (site, metrics) =>
            {
                if (site == "frame") { live.Add(metrics.HashMemoryBytes); }
                return false;
            };
            (await Rows(session, "SELECT a.id FROM a JOIN LATERAL (SELECT a.id AS x) d ON d.x < 0")).ShouldBeEmpty();
        }
        finally { SqlPlanExecutor.SkipLateralReservation = null; }
        live.Count.ShouldBe(3);
        live.Distinct().ShouldHaveSingleItem().ShouldBeGreaterThan(0L);
        AssertReleased(session, grant);
    }

    private static void AssertReleased(SqlDatabaseSession session, long grant)
    {
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
    }

    private static async Task Seed(SqlDatabaseSession session)
    {
        await Execute(session, "CREATE TABLE a(id INT)");
        await Execute(session, "INSERT INTO a VALUES(1),(2),(3)");
    }

    private static async Task Execute(SqlDatabaseSession session, string sql)
    {
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        if (result is DatabaseResultSet rows) { await rows.DisposeAsync(); }
    }

    private static async Task<List<object?[]>> Rows(SqlDatabaseSession session, string sql)
    {
        await using var rows = (await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None)).ShouldBeAssignableTo<DatabaseResultSet>();
        var output = new List<object?[]>();
        await foreach (var row in rows.GetRowsAsync(CancellationToken.None))
        { output.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return output;
    }
}
