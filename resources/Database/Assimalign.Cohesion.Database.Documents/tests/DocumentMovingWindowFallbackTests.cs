using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentMovingWindowFallbackTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Moving windows: a nested ROWS sum preserves replay admission and failure location")]
    [InlineData("CURRENT ROW")]
    [InlineData("1 FOLLOWING")]
    public async Task Execute_NestedRowsAtReplayBudget_ShouldPreserveAdmissionAndDiagnosticAsync(string end)
    {
        // Arrange
        const int count = 512;
        string input = string.Join(",", Enumerable.Range(1, count));
        var request = DocumentQueryRequest.FromOql($"SELECT SUM(s.k) OVER (ORDER BY s.k ROWS BETWEEN 1 PRECEDING AND {end}) AS v " +
            $"FROM (SELECT x AS k, x AS j FROM [{input}] AS x) AS s");
        var replay = await ReadDecimalsAsync(request, 2_000_000, true);
        replay.Error.ShouldBeNull();
        replay.Bits.Length.ShouldBe(count * 4);

        // Act
        var admitted = await ReadDecimalsAsync(request, replay.Peak, false);
        long shortGrant = replay.Peak - 1;
        var refusedReplay = await ReadDecimalsAsync(request, shortGrant, true);
        var refusedMoving = await ReadDecimalsAsync(request, shortGrant, false);

        // Assert
        admitted.Error.ShouldBeNull();
        admitted.Bits.ShouldBe(replay.Bits);
        var expected = refusedReplay.Error.ShouldNotBeNull();
        expected.Code.ShouldBe("CD05018");
        expected.Start.ShouldBeNull();
        expected.End.ShouldBeNull();
        var actual = refusedMoving.Error.ShouldNotBeNull();
        (actual.Code, actual.Message, actual.Start, actual.End).ShouldBe((expected.Code, expected.Message, expected.Start, expected.End));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving windows: a refused result charge replays the current row with identical decimal bits")]
    [InlineData(0, 10)]
    [InlineData(2, 5)]
    [InlineData(3, 2)]
    [InlineData(5, 8)]
    public async Task Execute_ResultChargeAtPartitionPosition_ShouldResumeWithExactReplayResultsAsync(int position, int visits)
    {
        // Arrange. Four ordered rows per partition put the final case in the second partition.
        var request = DocumentQueryRequest.FromOql("SELECT SUM(r.v) OVER (PARTITION BY r.p ORDER BY r.i " +
            "ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS s FROM [" +
            "{p:0,i:0,v:2000.10},{p:0,i:1,v:0.017},{p:0,i:2,v:-2000.10},{p:0,i:3,v:1}," +
            "{p:1,i:0,v:1.2500},{p:1,i:1,v:-1},{p:1,i:2,v:0.030},{p:1,i:3,v:2}] AS r ORDER BY r.p,r.i");
        var replay = await ReadDecimalsAsync(request, 100_000, true);

        // Act
        var resumed = await ReadDecimalsAsync(request, 100_000, false, DocumentWindowCharge.Result, position + 1);

        // Assert
        replay.Error.ShouldBeNull();
        resumed.Error.ShouldBeNull();
        replay.Bits.Length.ShouldBe(8 * 4);
        resumed.Bits.ShouldBe(replay.Bits);
        resumed.OutputsBeforeRefusal.ShouldBe(position);
        resumed.FallbackVisits.ShouldBe(visits);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving windows: constructor, input and deque growth refusals resume at the first unpublished row")]
    [InlineData("SUM", "MovingInputs", 1, 0, 33)]
    [InlineData("SUM", "FrameVisit", 3, 2, 30)]
    [InlineData("MIN", "MovingQueue", 2, 4, 23)]
    public async Task Execute_StateAllocationAtCapacity_ShouldResumeFromFirstUnpublishedRowAsync(
        string aggregate, string charge, int occurrence, int published, int visits)
    {
        // Arrange. Increasing inputs fill the MIN deque. Its fifth candidate requires growth.
        var request = DocumentQueryRequest.FromOql($"SELECT {aggregate}(x) OVER (ORDER BY x ROWS BETWEEN 5 PRECEDING AND CURRENT ROW) AS v " +
            "FROM [1.01,2.02,3.03,4.04,5.05,6.06,7.07,8.08] AS x");
        var replay = await ReadDecimalsAsync(request, 100_000, true);

        // Act
        var resumed = await ReadDecimalsAsync(request, 100_000, false, Enum.Parse<DocumentWindowCharge>(charge), occurrence);

        // Assert
        replay.Error.ShouldBeNull();
        resumed.Error.ShouldBeNull();
        resumed.Bits.ShouldBe(replay.Bits);
        resumed.OutputsBeforeRefusal.ShouldBe(published);
        resumed.FallbackVisits.ShouldBe(visits);
    }

    private static async Task<(long Peak, int[] Bits, Diagnostic? Error, int OutputsBeforeRefusal, int FallbackVisits)> ReadDecimalsAsync(
        DocumentQueryRequest request, long grant, bool forceRestart, DocumentWindowCharge? refuseAt = null, int occurrence = 1)
    {
        await using var engine = DocumentDatabaseEngine.Create("moving-rows", new() { StatementMemoryBudget = grant });
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        return await db.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(CancellationToken.None);
            using var pressure = memory.Reserve();
            int outputs = 0, outputsBeforeRefusal = -1, occurrences = 0;
            int fallbacks = 0, forcedPartitions = 0, fallbackVisits = 0;
            bool replayingPartition = false;
            db.SkipWindowCharge = charge =>
            {
                if (charge == DocumentWindowCharge.FrameState) { replayingPartition = false; }
                if (charge == DocumentWindowCharge.FrameVisit && replayingPartition) { fallbackVisits++; }
                if (charge == DocumentWindowCharge.ForceRestart && forceRestart) { forcedPartitions++; return true; }
                if (charge == refuseAt && ++occurrences == occurrence)
                {
                    outputsBeforeRefusal = outputs;
                    pressure.Charge(grant - memory.Bytes);
                }
                if (charge == DocumentWindowCharge.Result) { outputs++; }
                if (charge == DocumentWindowCharge.MovingFallback)
                {
                    fallbacks++;
                    replayingPartition = true;
                    pressure.Rewind(0);
                }
                return false;
            };
            var bits = new List<int>();
            Diagnostic? error = null;
            try
            {
                await using var result = (DatabaseResultSet)await DocumentPlanExecutor.ExecuteAsync(db, operation, request.Statement, null, CancellationToken.None);
                await foreach (var row in result.GetRowsAsync(CancellationToken.None))
                { bits.AddRange(decimal.GetBits(row.GetValue(0).ShouldBeOfType<decimal>())); }
            }
            catch (DatabaseException failure) { error = failure.Diagnostics.ShouldHaveSingleItem(); }
            finally { db.SkipWindowCharge = null; }

            if (forceRestart) { forcedPartitions.ShouldBeGreaterThan(0); }
            if (refuseAt.HasValue)
            {
                occurrences.ShouldBeGreaterThanOrEqualTo(occurrence);
                fallbacks.ShouldBe(1);
            }
            memory.Bytes.ShouldBe(0L);
            return (memory.PeakBytes, bits.ToArray(), error, outputsBeforeRefusal, fallbackVisits);
        }, CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Moving windows: interruption during or after fallback releases bytes and capped visits")]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Execute_InterruptedFallback_ShouldReleaseMovingAndReplayStateAsync(bool cancel, bool duringReplay)
    {
        // Arrange. The first callback takes the capped replay path before the moving SUM starts.
        const long grant = 100_000;
        using var cancellation = new CancellationTokenSource();
        int finalAdds = 0, finalFinishes = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("moving-unwind");
        builder.Options.StatementMemoryBudget = grant;
        builder.Functions.Add(DocumentAggregateFunction.Create<int, decimal, int>("visit_rows", () => 0, (n, _) => n + 1, n => n));
        builder.Functions.Add(DocumentAggregateFunction.Create<int, decimal, int>("interrupt_rows", () => 0,
            (n, _) =>
            {
                finalAdds++;
                if (cancel) { cancellation.Cancel(); }
                else { throw new InvalidOperationException("callback failed"); }
                return n + 1;
            }, n => { finalFinishes++; return n; }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        string third = !cancel && duringReplay ? "'bad'" : "3";
        var request = DocumentQueryRequest.FromOql("SELECT visit_rows(r.i) OVER w AS a,SUM(r.v) OVER w AS s,interrupt_rows(r.i) OVER w AS b " +
            $"FROM [{{i:1,v:1}},{{i:2,v:2}},{{i:3,v:{third}}},{{i:4,v:4}}] AS r WINDOW w AS (ORDER BY r.i ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)");

        // Act
        DocumentAggregateMemory? statement = null;
        await db.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(cancellation.Token);
            statement = memory;
            using var pressure = memory.Reserve();
            bool moving = false, fallback = false;
            int movingOutputs = 0, replayVisits = 0;
            db.SkipWindowCharge = charge =>
            {
                if (charge == DocumentWindowCharge.MovingState) { moving = true; }
                if (moving && !fallback && charge == DocumentWindowCharge.Result && ++movingOutputs == 2)
                { pressure.Charge(grant - memory.Bytes); }
                if (charge == DocumentWindowCharge.MovingFallback)
                {
                    pressure.Rewind(0);
                    fallback = true;
                    memory.WindowRestartVisits.ShouldBeGreaterThan(0);
                }
                if (fallback && charge == DocumentWindowCharge.FrameVisit && ++replayVisits == 1 && duringReplay && cancel)
                { cancellation.Cancel(); }
                return false;
            };
            try
            {
                async Task Execute() => await DocumentPlanExecutor.ExecuteAsync(db, operation, request.Statement, null, cancellation.Token);
                if (cancel) { await Should.ThrowAsync<OperationCanceledException>(Execute); }
                else
                {
                    var error = await Should.ThrowAsync<DatabaseException>(Execute);
                    error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(duringReplay ? "CD02008" : "CD05017");
                }
            }
            finally
            {
                db.SkipWindowCharge = null;
                pressure.Rewind(0);
            }

            // Assert
            movingOutputs.ShouldBe(2);
            fallback.ShouldBeTrue();
            replayVisits.ShouldBeGreaterThan(0);
            memory.Bytes.ShouldBe(0L);
            return true;
        }, CancellationToken.None);
        statement.ShouldNotBeNull().WindowRestartVisits.ShouldBe(0);
        finalAdds.ShouldBe(duringReplay ? 0 : 1);
        finalFinishes.ShouldBe(0);
    }
}
