using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlWindowPositionFailureTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Late expression errors preserve the row operator's diagnostics")]
    [InlineData("ROW_NUMBER() OVER(ORDER BY 1/(id-33))")]
    [InlineData("SUM(1/(id-33)) OVER(ORDER BY id)")]
    [InlineData("LEAD(v,1,1/(id-33)) OVER(ORDER BY id)")]
    [InlineData("SUM(v) FILTER(WHERE 1/(id-33)>0) OVER(ORDER BY k)")]
    [InlineData("LAG(v,1/(id-33)) OVER(ORDER BY id)")]
    [InlineData("SUM(CAST('79228162514264337593543950335' AS DECIMAL)) OVER(ORDER BY id)")]
    [InlineData("ROW_NUMBER() OVER(ORDER BY id) + 1/(id-33)", false)]
    public async Task Execute_LateErrors_ShouldRetryOnlyBeforeOutputAsync(string expression, bool retry = true)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(33);
        string sql = $"SELECT id,{expression} FROM t";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var result = await query.RunAsync(sql);

        // Assert
        expected.Error.ShouldNotBeNull(sql);
        result.ShouldMatch(expected, sql);
        query.Phases.Contains("retry").ShouldBe(retry);
        query.Phases.Contains("output").ShouldBe(!retry);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - FILTER protects arguments, and an unused navigation default can restart")]
    public async Task Execute_SkippedExpressions_ShouldAvoidSpeculativeErrorsAsync()
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(43);
        string[] expressions =
        [
            "SUM(1/(id-33)) FILTER(WHERE id<>33) OVER(ORDER BY id)",
            "LAG(v,1,1/(id-33)) OVER(ORDER BY id)",
        ];
        for (int i = 0; i < expressions.Length; i++)
        {
            string sql = $"SELECT {expressions[i]} FROM t";

            // Act
            var expected = await query.RunAsync(sql, force: true);
            var result = await query.RunAsync(sql);

            // Assert
            result.Error.ShouldBeNull(sql);
            result.ShouldMatch(expected, sql);
            query.Phases.Contains("retry").ShouldBe(i == 1);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Output refusal keeps every input row and restores analyzed work")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_OutputRefusal_ShouldRestoreInputAndCountersAsync(bool analyze)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(false);
        await query.SeedAsync(80);
        string sql = (analyze ? "EXPLAIN ANALYZE " : "") +
            "SELECT id,SUM(v) OVER(ORDER BY k RANGE 2 PRECEDING),RANK() OVER(ORDER BY k) FROM t";
        var expected = await query.RunAsync(sql, force: true);
        long visits = query.Metrics.WindowFrameWorkVisits;
        int reservations = 0;
        query.Observe = phase =>
        {
            if (phase != "output") { return; }
            SqlStatementMetrics.AfterMemoryReservation = (_, _) =>
            {
                if (++reservations == 9) { throw SqlExecutionException.StatementMemoryBudget(262144); }
            };
        };

        // Act
        SqlPositionWindowCase.Answer actual;
        try { actual = await query.RunAsync(sql); }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        query.Phases.ShouldContain("retry");
        query.Phases.ShouldContain("rows");
        actual.Error.ShouldBeNull();
        query.Metrics.WindowFrameWorkVisits.ShouldBe(visits);
        if (analyze)
        {
            var reference = expected.Rows.Single(r => Equals(r[2], "WindowAgg"));
            var retried = actual.Rows.Single(r => Equals(r[2], "WindowAgg"));
            retried[5].ShouldBe(reference[5]);
        }
        else { actual.ShouldMatch(expected, sql); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Both spool passes release temporary runs after success or output failure")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_SpooledInput_ShouldReadTwiceAndDisposeAsync(bool fail)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(true);
        await query.SeedAsync(480);
        string output = fail ? "1/(id-459)" : "id";
        string sql = $"SELECT {output},LENGTH(pad),LAG(v) OVER(PARTITION BY p ORDER BY k) FROM t";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var result = await query.RunAsync(sql);

        // Assert
        query.Phases.Count(p => p == "read").ShouldBe(2);
        query.Phases.ShouldNotContain("retry");
        (result.Error is not null).ShouldBe(fail);
        result.ShouldMatch(expected, sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cancellation at each execution phase unwinds the input without retry")]
    [InlineData("keys", 1)]
    [InlineData("read", 1)]
    [InlineData("sort", 1)]
    [InlineData("functions", 1)]
    [InlineData("output", 1)]
    [InlineData("read", 2)]
    public async Task Execute_CanceledPhase_ShouldDisposeWithoutRetryAsync(string phase, int occurrence)
    {
        // Arrange
        await using var query = new SqlPositionWindowCase(true);
        await query.SeedAsync(480);
        using var cancel = new CancellationTokenSource();
        query.Observe = current => { if (current == phase && --occurrence == 0) { cancel.Cancel(); } };

        // Act
        var execute = () => query.RunAsync("SELECT LENGTH(pad),RANK() OVER(ORDER BY k) FROM t", token: cancel.Token);

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(execute);
        query.Phases.ShouldNotContain("retry");
        query.Phases.ShouldNotContain("rows");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Indexed LAG reuses neighboring rows across peer lookahead")]
    public async Task Execute_IndexedLag_ShouldDecodeEachNeighborOnceAsync()
    {
        // Arrange
        const int count = 3200;
        await using var query = new SqlPositionWindowCase(true);
        await query.SeedAsync(count);
        int reads = 0;
        SqlRowCollector.ObserveBuffer = (phase, _) => { if (phase == "window-partition-read") { reads++; } };

        // Act
        SqlPositionWindowCase.Answer result;
        try { result = await query.RunAsync("SELECT LAG(id) OVER(ORDER BY id) FROM t", force: true); }
        finally { SqlRowCollector.ObserveBuffer = null; }

        // Assert
        result.Error.ShouldBeNull();
        result.Rows.Count.ShouldBe(count);
        result.Rows[0][0].ShouldBeNull();
        result.Rows[^1][0].ShouldBe(count - 1);
        reads.ShouldBeInRange(count, count + 4);
    }
}
