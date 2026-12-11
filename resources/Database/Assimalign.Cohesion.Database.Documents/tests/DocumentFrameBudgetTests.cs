using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentFrameBudgetTests
{
    private readonly ITestOutputHelper _output;

    public DocumentFrameBudgetTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: each retained buffer refuses one byte below its measured peak")]
    [InlineData("FrameState", "SUM(x)")]
    [InlineData("NullIndex", "LAST_VALUE(x) IGNORE NULLS")]
    [InlineData("Accumulator", "record_sum(x)")]
    [InlineData("Distinct", "SUM(DISTINCT x)")]
    [InlineData("Result", "FIRST_VALUE(x)")]
    [InlineData("ArrayInput", "ARRAY_AGG(x)")]
    [InlineData("ArrayOutput", "ARRAY_AGG(x)")]
    [InlineData("ReplayScratch", "record_sum(x)")]
    [InlineData("ReplayScratch", "LAST_VALUE(x) IGNORE NULLS")]
    public Task Execute_BufferReservation_ShouldBoundPeakAndKillSkippedChargeAsync(string name, string call)
        => VerifyReservationAsync(name, call, "ROWS UNBOUNDED PRECEDING");

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving frames: every retained buffer refuses one byte below its measured peak")]
    [InlineData("PeerIndex", "COUNT(*)", "GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING")]
    [InlineData("RangeCursors", "SUM(x)", "RANGE BETWEEN 1 PRECEDING AND 1 FOLLOWING")]
    [InlineData("ExclusionIntervals", "SUM(x)", "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE TIES")]
    [InlineData("MovingState", "VARIANCE(x)", "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING")]
    [InlineData("MovingQueue", "MIN(x)", "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING EXCLUDE TIES")]
    [InlineData("MovingInputs", "COUNT(x)", "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING")]
    [InlineData("MovingInputs", "SUM(x)", "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING")]
    [InlineData("MovingInputs", "MAX(x)", "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING")]
    public Task Execute_MovingBuffer_ShouldBoundPeakAndKillSkippedChargeAsync(string name, string call, string frame)
        => VerifyReservationAsync(name, call, frame);

    private async Task VerifyReservationAsync(string name, string call, string frame)
    {
        // Arrange. LIMIT keeps scalar output small while all frame values and live fold state coexist.
        var category = Enum.Parse<DocumentWindowCharge>(name);
        bool mandatoryBoundary = category is DocumentWindowCharge.PeerIndex or DocumentWindowCharge.RangeCursors or DocumentWindowCharge.ExclusionIntervals;
        bool optionalState = category is DocumentWindowCharge.MovingState or DocumentWindowCharge.MovingQueue or DocumentWindowCharge.MovingInputs;
        var query = DocumentQueryRequest.FromOql($"SELECT {call} OVER (ORDER BY x {frame}) IS VALUED AS v FROM [1,2,3,4] AS x LIMIT 1");
        long peak = await RunAsync(1_000_000, false, false);

        // Act / Assert
        (await RunAsync(peak, false, false)).ShouldBe(peak);
        (await RunAsync(peak - 1, false, true)).ShouldBeLessThan(peak);
        long skipped = await RunAsync(peak - 1, true, false);
        skipped.ShouldBeLessThan(peak);
        _output.WriteLine($"{name} peak={peak}; mutant peak={skipped}; refusal grant={peak - 1}.");

        async Task<long> RunAsync(long grant, bool skip, bool refuse)
        {
            int hits = 0, forced = 0, disabled = 0;
            var builder = DocumentDatabaseEngine.CreateBuilder("frame-grant");
            builder.Options.StatementMemoryBudget = grant;
            builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("record_sum", () => 0m, (state, x) => state + x, x => x));
            await using var engine = builder.Build();
            var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
            await using var session = await db.CreateSessionAsync(CancellationToken.None);
            db.SkipWindowCharge = charge =>
            {
                // Isolate required boundary storage from optional moving state. A failed
                // optional reservation is observable only when the mutant disables replay.
                if (mandatoryBoundary && charge == DocumentWindowCharge.ForceRestart) { forced++; return true; }
                if (optionalState && charge == DocumentWindowCharge.DisableMovingFallback) { disabled++; return true; }
                if (charge != category) { return false; }
                hits++;
                return skip;
            };
            try
            {
                DocumentAggregateMemory? retained = null;
                long observed = await db.RunAsync(session, async operation =>
                {
                    var memory = operation.GetStatementMemory(CancellationToken.None);
                    retained = memory;
                    if (refuse)
                    {
                        var error = await Should.ThrowAsync<DatabaseException>(async () =>
                            await DocumentPlanExecutor.ExecuteAsync(db, operation, query.Statement, null, CancellationToken.None));
                        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05018");
                    }
                    else
                    {
                        await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(db, operation, query.Statement, null, CancellationToken.None);
                        int rows = 0;
                        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetBoolean(0).ShouldBeTrue(); rows++; }
                        rows.ShouldBe(1);
                    }
                    memory.Bytes.ShouldBe(0L);
                    return memory.PeakBytes;
                }, CancellationToken.None);
                retained.ShouldNotBeNull().WindowRestartVisits.ShouldBe(0);
                hits.ShouldBeGreaterThan(0);
                if (mandatoryBoundary) { forced.ShouldBe(1); }
                if (optionalState && refuse) { disabled.ShouldBe(1); }
                observed.ShouldBeLessThanOrEqualTo(grant);
                return observed;
            }
            finally { db.SkipWindowCharge = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: moving member visits consume statement work and the mutant changes admission")]
    public async Task Execute_FrameMembers_ShouldConsumeSharedWorkAsync()
    {
        // Arrange. Find the exact grant for the query, including expression and sort work.
        var query = DocumentQueryRequest.FromOql("SELECT SUM(x) OVER (ORDER BY x ROWS BETWEEN 4 PRECEDING AND 1 FOLLOWING) AS v FROM [1,2,3,4,5,6,7,8] AS x LIMIT 1");
        int low = 1, high = 8_192;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if ((await RunAsync(middle, false)).Success) { high = middle; }
            else { low = middle + 1; }
        }

        // Act
        var exact = await RunAsync(high, false);
        var shortGrant = await RunAsync(high - 1, false);
        var mutant = await RunAsync(high - 1, true);

        // Assert
        exact.ShouldBe((true, 8));
        shortGrant.Success.ShouldBeFalse();
        shortGrant.Visits.ShouldBeGreaterThan(0);
        mutant.ShouldBe(exact);
        _output.WriteLine($"Production work={high}; mutant admits grant={high - 1}; candidate visits={mutant.Visits}.");

        async Task<(bool Success, int Visits)> RunAsync(int grant, bool skip)
        {
            await using var engine = DocumentDatabaseEngine.Create("frame-work-grant", new() { StatementWorkBudget = grant });
            var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
            await using var session = await db.CreateSessionAsync(CancellationToken.None);
            int visits = 0;
            db.SkipWindowCharge = charge =>
            {
                if (charge != DocumentWindowCharge.FrameVisit) { return false; }
                visits++;
                return skip;
            };
            try
            {
                bool success = await db.RunAsync(session, async operation =>
                {
                    var memory = operation.GetStatementMemory(CancellationToken.None);
                    try
                    {
                        await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(db, operation, query.Statement, null, CancellationToken.None);
                        await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetValue(0).ShouldBe(3m); }
                        return true;
                    }
                    catch (DatabaseException error)
                    {
                        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD05020");
                        return false;
                    }
                    finally { memory.Bytes.ShouldBe(0L); }
                }, CancellationToken.None);
                return (success, visits);
            }
            finally { db.SkipWindowCharge = null; }
        }
    }
}
