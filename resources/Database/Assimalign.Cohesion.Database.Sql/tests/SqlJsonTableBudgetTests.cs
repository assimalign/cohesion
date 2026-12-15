using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlJsonTableBudgetTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE holds the active nested item sequence within the statement grant")]
    public async Task ExecuteAsync_NestedItems_ShouldRefuseOneByteBelowPeak()
    {
        string doc = "[[" + string.Join(',', Enumerable.Repeat("1", 1024)) + "]]";
        string sql = "SELECT i FROM JSON_TABLE('" + doc + "', '$[*]' COLUMNS (" +
            "NESTED '$[*]' COLUMNS (i FOR ORDINALITY))) jt WHERE i = 0";

        long peak = await MeasureAsync(262144, true);
        peak.ShouldBeGreaterThan(32L * 1024 + 12L * doc.Length);
        (await MeasureAsync(peak, true)).ShouldBe(peak);
        (await MeasureAsync(peak - 1, false)).ShouldBeLessThan(peak);

        async Task<long> MeasureAsync(long grant, bool fits)
        {
            await using var engine = SqlDatabaseEngine.Create("jt-memory", new() { StatementMemoryBudget = grant });
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            if (fits) { (await SqlJsonTableTests.RowsAsync(session, sql)).ShouldBeEmpty(); }
            else { (await SqlJsonTableTests.FailureAsync(session, sql)).ShouldBe("CS05094"); }
            SqlJsonTableTests.Released(session);
            return session.LastStatementMetrics.ShouldNotBeNull().PeakHashMemoryBytes;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - JSON_TABLE cannot suppress the statement visit cap or reset it per outer row")]
    public async Task ExecuteAsync_WorkLimit_ShouldCountAcrossInvocations()
    {
        await using var engine = SqlDatabaseEngine.Create("jt-work", new() { StatementMemoryBudget = 131072 });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string doc = "[" + string.Join(',', Enumerable.Repeat("1", 500)) + "]";
        string sql = "SELECT count(*) FROM generate_series(1,1000) s(k) CROSS JOIN JSON_TABLE('" + doc +
            "', '$[*]' PASSING s.k AS k COLUMNS (i FOR ORDINALITY) EMPTY ON ERROR) jt";

        (await SqlJsonTableTests.FailureAsync(session, sql)).ShouldBe("CS05094");
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        SqlJsonPathExecution.VisitsFor(metrics).ShouldBeGreaterThan(990000L);
        SqlJsonTableTests.Released(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation during JSON_TABLE expansion releases the active scan and preserves the session")]
    public async Task ExecuteAsync_CancelNestedRows_ShouldUnwind()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = SqlDatabaseEngine.CreateBuilder("jt-cancel");
        int visits = 0;
        builder.Functions.Add(SqlScalarFunction.Create("cancel_at", (int n) =>
        {
            if (++visits == 100) { stop.Cancel(); }
            return n;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(stop.Token);
        var database = await engine.CreateDatabaseAsync("db", stop.Token);
        await using var session = await database.CreateSessionAsync(stop.Token);
        string doc = "[[" + string.Join(',', Enumerable.Repeat("1", 2000)) + "]]";
        string sql = "SELECT * FROM JSON_TABLE('" + doc +
            "', '$[*]' COLUMNS (NESTED '$[*]' COLUMNS (v INT DEFAULT cancel_at(1) ON EMPTY))) jt";

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await using var rows = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: stop.Token);
            await foreach (var _ in rows.GetRowsAsync(stop.Token)) { }
        });
        visits.ShouldBe(100);
        SqlJsonTableTests.Released(session);
        (await SqlJsonTableTests.RowsAsync(session, "SELECT * FROM JSON_TABLE('1','$' COLUMNS(i FOR ORDINALITY))")).ShouldBe([[1]]);
    }
}
