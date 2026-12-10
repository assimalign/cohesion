using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentMovingWindowBudgetTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Moving frames: each aggregate completes at the measured ordered replay peak")]
    [InlineData("COUNT(*)")]
    [InlineData("COUNT(s.k)")]
    [InlineData("COUNT(s.t)")]
    [InlineData("SUM(s.k)")]
    [InlineData("AVG(s.k)")]
    [InlineData("RATIO_TO_REPORT(s.k)")]
    [InlineData("RATIO_TO_REPORT(s.t)")]
    [InlineData("MIN(s.k)")]
    [InlineData("MIN(s.t)")]
    [InlineData("MAX(s.k)")]
    [InlineData("MAX(s.t)")]
    [InlineData("STDDEV(s.k)")]
    [InlineData("STDDEV(s.t)")]
    [InlineData("VARIANCE(s.k)")]
    [InlineData("VARIANCE(s.t)")]
    [InlineData("BOOL_AND(s.k > 2)")]
    [InlineData("BOOL_AND(s.t)")]
    [InlineData("BOOL_OR(s.k > 2)")]
    [InlineData("BOOL_OR(s.t)")]
    [InlineData("EVERY(s.k > 2)")]
    [InlineData("EVERY(s.t)")]
    public async Task Execute_RestartPeakGrant_ShouldReturnEveryFrameAsync(string call)
    {
        // Arrange
        var input = Rows(32);
        foreach (string unit in new[] { "ROWS", "RANGE", "GROUPS" })
        {
            string query = $"SELECT {call} OVER (ORDER BY s.k {unit} BETWEEN 1 PRECEDING AND CURRENT ROW) AS v FROM @rows AS s";
            int forced = 0;
            var restart = await RunAsync(query, input, 2_000_000, (charge, memory) =>
            {
                if (charge != DocumentWindowCharge.ForceRestart) { return false; }
                forced++;
                return true;
            });

            // Act
            var actual = await RunAsync(query, input, restart.Peak, null);

            // Assert
            forced.ShouldBe(1);
            restart.Values.Count.ShouldBe(32);
            actual.Values.ShouldBe(restart.Values);
            actual.Peak.ShouldBeLessThanOrEqualTo(restart.Peak);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving frames: disabling fallback refuses a wide input at its replay grant")]
    [InlineData("COUNT(s.t)")]
    [InlineData("MAX(s.t)")]
    public async Task Execute_WideArgumentAtReplayGrant_ShouldKillDisabledFallbackAsync(string call)
    {
        // Arrange. LIMIT only trims the scalar output after the window has retained all frame results.
        string query = $"SELECT {call} OVER (ORDER BY s.k ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) IS VALUED AS v FROM @rows AS s LIMIT 1";
        var input = Rows(8);
        int forced = 0, fallbacks = 0, disabled = 0;
        var restart = await RunAsync(query, input, 2_000_000, (charge, memory) =>
        {
            if (charge != DocumentWindowCharge.ForceRestart) { return false; }
            forced++;
            return true;
        });

        // Act
        var actual = await RunAsync(query, input, restart.Peak, (charge, memory) =>
        {
            if (charge == DocumentWindowCharge.MovingFallback) { fallbacks++; }
            return false;
        });
        var mutant = await Should.ThrowAsync<DatabaseException>(async () =>
            await RunAsync(query, input, restart.Peak, (charge, memory) =>
            {
                if (charge != DocumentWindowCharge.DisableMovingFallback) { return false; }
                disabled++;
                return true;
            }));

        // Assert
        forced.ShouldBe(1);
        fallbacks.ShouldBe(1);
        disabled.ShouldBe(1);
        actual.Values.ShouldBe(restart.Values);
        mutant.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving frames: inverse inputs and live deque candidates bound retained bytes per position")]
    [InlineData("COUNT(*)", 0, false)]
    [InlineData("COUNT(s.t)", 0, false)]
    [InlineData("BOOL_AND(s.k > 2)", 0, false)]
    [InlineData("BOOL_OR(s.t)", 0, false)]
    [InlineData("EVERY(s.k > 2)", 0, false)]
    [InlineData("SUM(s.k)", 16, false)]
    [InlineData("AVG(s.k)", 16, false)]
    [InlineData("RATIO_TO_REPORT(s.k)", 16, false)]
    [InlineData("STDDEV(s.k)", 16, false)]
    [InlineData("VARIANCE(s.k)", 16, false)]
    [InlineData("MIN(s.t)", 0, true)]
    [InlineData("MAX(s.t)", 0, true)]
    public async Task Execute_MovingInputs_ShouldRetainOnlyInverseDataOrLiveCandidatesAsync(string call, int decimalBytes, bool extrema)
    {
        // Arrange. Sample at publication so both paths have retained exactly the same preceding results.
        const int count = 384;
        string query = $"SELECT {call} OVER (ORDER BY s.k ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) IS VALUED AS v FROM @rows AS s LIMIT 1";
        var input = Rows(count);
        var restartBytes = new List<long>();
        var movingBytes = new List<long>();
        int forced = 0, transitions = 0, fallbacks = 0;
        await RunAsync(query, input, 8_000_000, (charge, memory) =>
        {
            if (charge == DocumentWindowCharge.Result) { restartBytes.Add(memory.Bytes); }
            if (charge != DocumentWindowCharge.ForceRestart) { return false; }
            forced++;
            return true;
        });

        // Act
        await RunAsync(query, input, 8_000_000, (charge, memory) =>
        {
            if (charge == DocumentWindowCharge.Result) { movingBytes.Add(memory.Bytes); }
            if (charge == DocumentWindowCharge.Transition) { transitions++; }
            if (charge == DocumentWindowCharge.MovingFallback) { fallbacks++; }
            return false;
        });

        // Assert. Two bits track inverse admission. Each admitted numeric slot has a decimal.
        // Two wide candidates and the small deque backing array fit in 2 KiB for this two-row frame.
        long bound = 2048 + (extrema ? 2048 : (count + 3) / 4 + count * decimalBytes);
        forced.ShouldBe(1);
        transitions.ShouldBe(count);
        fallbacks.ShouldBe(0);
        movingBytes.Count.ShouldBe(count);
        restartBytes.Count.ShouldBe(count);
        movingBytes.Zip(restartBytes, (moving, replay) => moving - replay).Max().ShouldBeLessThanOrEqualTo(bound);
    }

    private static JsonElement Rows(int count)
    {
        string prefix = new string('q', 297);
        using var document = JsonDocument.Parse("[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
            "{\"k\":" + (i / 2).ToString(CultureInfo.InvariantCulture) + ",\"t\":\"" + prefix +
            i.ToString("D3", CultureInfo.InvariantCulture) + "\"}")) + "]");
        return document.RootElement.Clone();
    }

    private static async Task<(long Peak, List<object?> Values)> RunAsync(string query, JsonElement input, long grant,
        Func<DocumentWindowCharge, DocumentAggregateMemory, bool>? hook)
    {
        await using var engine = DocumentDatabaseEngine.Create("moving-frame-grant", new() { StatementMemoryBudget = grant });
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        var request = DocumentQueryRequest.FromOql(query);
        var parameters = new Dictionary<string, object?> { ["rows"] = input };
        return await db.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            var values = new List<object?>();
            if (hook is not null) { db.SkipWindowCharge = charge => hook(charge, memory); }
            try
            {
                await using (var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(db, operation,
                    request.Statement, parameters, CancellationToken.None))
                {
                    await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { values.Add(row.GetValue(0)); }
                }
                memory.PeakBytes.ShouldBeLessThanOrEqualTo(grant);
                return (memory.PeakBytes, values);
            }
            finally
            {
                db.SkipWindowCharge = null;
                memory.Bytes.ShouldBe(0);
            }
        }, CancellationToken.None);
    }
}
