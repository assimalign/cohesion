using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentFrameWorkTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: whole and growing folds and direct value reads visit linearly")]
    [InlineData(32)]
    [InlineData(96)]
    public async Task Execute_LinearFrames_ShouldVisitOneMemberPerTransitionAsync(int count)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("frame-work", new());
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        string source = "[" + string.Join(",", Enumerable.Range(1, count)) + "]";
        var cases = new (string Call, string Frame, Func<int, decimal> Reference, int Visits)[]
        {
            ("SUM(x)", "", _ => Enumerable.Range(1, count).Sum(), count),
            ("SUM(x)", "ORDER BY x", n => Enumerable.Range(1, n).Sum(), count),
            ("SUM(x)", "ORDER BY x ROWS UNBOUNDED PRECEDING", n => Enumerable.Range(1, n).Sum(), count),
            ("FIRST_VALUE(x) RESPECT NULLS", "ORDER BY x", _ => 1, count),
            ("LAST_VALUE(x) RESPECT NULLS", "ORDER BY x", n => n, count),
            ("NTH_VALUE(x,1) FROM LAST RESPECT NULLS", "ORDER BY x", n => n, count),
            ("SUM(x)", "ORDER BY x ROWS BETWEEN 2 PRECEDING AND CURRENT ROW",
                n => Enumerable.Range(Math.Max(1, n - 2), Math.Min(n, 3)).Sum(), 3 * count - 3)
        };

        // Act / Assert
        foreach (var sample in cases)
        {
            int visits = 0;
            db.SkipWindowCharge = charge =>
            {
                if (charge == DocumentWindowCharge.FrameVisit) { visits++; }
                return false;
            };
            try
            {
                var rows = await DocumentSubqueryTests.RowsAsync(session, $"SELECT x AS n,{sample.Call} OVER ({sample.Frame}) AS v FROM {source} AS x ORDER BY n");
                rows.Select(row => Convert.ToDecimal(row.GetValue(1))).ShouldBe(Enumerable.Range(1, count).Select(sample.Reference), sample.Call);
                visits.ShouldBe(sample.Visits, sample.Call);
            }
            finally { db.SkipWindowCharge = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: registered callbacks and volatile arguments restart per growing frame")]
    public async Task Execute_CallbackFrames_ShouldReplayInOrderAndFinishOnceAsync()
    {
        // Arrange
        var trace = new List<string>();
        int volatileCalls = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-callbacks");
        builder.Functions.Add(DocumentAggregateFunction.Create<string, decimal, string>("record_frame",
            () => { trace.Add("start"); return ""; },
            (state, x) => { trace.Add(x.ToString(System.Globalization.CultureInfo.InvariantCulture)); return state + x; },
            state => { trace.Add("finish"); return state; }));
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("observe_input", value => { volatileCalls++; return value; }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, "SELECT record_frame(x) OVER w AS a," +
            "SUM(ABS(observe_input(x))) OVER w AS b FROM [3,1,2] AS x WINDOW w AS (ORDER BY x ROWS UNBOUNDED PRECEDING) ORDER BY x");

        // Assert
        rows.Select(row => row.GetString(0)).ShouldBe(new[] { "1", "12", "123" });
        rows.Select(row => row.GetValue(1)).ShouldBe(new object?[] { 1m, 3m, 6m });
        trace.ShouldBe(new[] { "start", "1", "finish", "start", "1", "2", "finish", "start", "1", "2", "3", "finish" });
        volatileCalls.ShouldBe(6);
        trace.Clear();
        var unique = await DocumentSubqueryTests.RowsAsync(session, "SELECT record_frame(DISTINCT x) OVER (ORDER BY x ROWS UNBOUNDED PRECEDING) AS a FROM [1,1,2] AS x ORDER BY x");
        unique.Select(row => row.GetString(0)).ShouldBe(new[] { "1", "1", "12" });
        trace.ShouldBe(new[] { "start", "1", "finish", "start", "1", "finish", "start", "1", "2", "finish" });
        trace.Clear();
        var whole = await DocumentSubqueryTests.RowsAsync(session, "SELECT record_frame(x) OVER () AS a FROM [1,2,3] AS x");
        whole.Select(row => row.GetString(0)).ShouldBe(new[] { "123", "123", "123" });
        trace.ShouldBe(new[] { "start", "1", "2", "3", "finish" });
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Frames: star and two-argument overloads honor masks, empty frames and statement flow")]
    public async Task Execute_RegisteredOverloads_ShouldPreserveArityAdmissionAndFlowAsync()
    {
        // Arrange. Each callback observes the initiating execution context and writes its invocation in order.
        var flow = new AsyncLocal<object?>();
        var marker = new object();
        flow.Value = marker;
        var star = new List<string>();
        var pair = new List<string>();
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-overloads");
        builder.Functions.Add(new DocumentFrameProbeAggregate(step => { flow.Value.ShouldBeSameAs(marker); star.Add(step); }));
        builder.Functions.Add(new DocumentFrameProbeAggregate(step => { flow.Value.ShouldBeSameAs(marker); pair.Add(step); },
            DocumentFunctionArgumentKind.Number, DocumentFunctionArgumentKind.String));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        const string query = "SELECT frame_probe(*) OVER w AS a,frame_probe(x.n,x.s) OVER w AS b " +
            "FROM [{i:1,n:2,s:'cat'},{i:2,n:3,s:false},{i:3,n:4,s:'xy'}] AS x WINDOW w AS (ORDER BY x.i ";

        // Act
        var rows = await DocumentSubqueryTests.RowsAsync(session, query + "ROWS UNBOUNDED PRECEDING) ORDER BY x.i");

        // Assert
        rows.Select(row => row.GetValue(0)).ShouldBe(new object?[] { 1m, 2m, 3m });
        rows.Select(row => row.GetValue(1)).ShouldBe(new object?[] { 6m, 6m, 14m });
        star.ShouldBe(new[] { "start", "add", "finish", "start", "add", "add", "finish", "start", "add", "add", "add", "finish" });
        pair.ShouldBe(new[] { "start", "add", "finish", "start", "add", "finish", "start", "add", "add", "finish" });
        star.Clear();
        pair.Clear();
        var empty = await DocumentSubqueryTests.RowsAsync(session, query + "ROWS BETWEEN 9 FOLLOWING AND 9 FOLLOWING)");
        empty.Count.ShouldBe(3);
        empty.ShouldAllBe(row => row.IsNull(0) && row.IsNull(1));
        star.ShouldBeEmpty();
        pair.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: failing or canceled transitions never finish the interrupted accumulator")]
    [InlineData("add")]
    [InlineData("finish")]
    [InlineData("cancel")]
    public async Task Execute_InterruptedReplay_ShouldReleaseWithoutAnotherCallbackAsync(string scenario)
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        int started = 0, added = 0, finished = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-unwind");
        builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("fragile_frame",
            () => { started++; return 0m; }, (state, x) =>
            {
                if (++added == 3 && scenario == "add") { throw new InvalidOperationException("add"); }
                if (added == 3 && scenario == "cancel") { cancellation.Cancel(); }
                return state + x;
            }, state =>
            {
                if (++finished == 2 && scenario == "finish") { throw new InvalidOperationException("finish"); }
                return state;
            }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        var request = DocumentQueryRequest.FromOql("SELECT fragile_frame(x) OVER (ORDER BY x ROWS UNBOUNDED PRECEDING) AS s FROM [1,2,3] AS x");

        // Act / Assert
        DocumentAggregateMemory? retained = null;
        await db.RunAsync(session, async operation =>
        {
            var memory = operation.GetStatementMemory(cancellation.Token);
            retained = memory;
            async Task Execute() => await DocumentPlanExecutor.ExecuteAsync(db, operation, request.Statement, null, cancellation.Token);
            if (scenario == "cancel") { await Should.ThrowAsync<OperationCanceledException>(Execute); }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(Execute);
                var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Code.ShouldBe("CD05017");
                diagnostic.Start.ShouldNotBeNull();
                error.InnerException.ShouldBeOfType<InvalidOperationException>();
            }
            memory.Bytes.ShouldBe(0L);
            return true;
        }, CancellationToken.None);
        retained.ShouldNotBeNull().WindowRestartVisits.ShouldBe(0);
        started.ShouldBe(2);
        added.ShouldBe(3);
        finished.ShouldBe(scenario == "finish" ? 2 : 1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Frames: the millionth replay visit is admitted and the next window shares its cap")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Execute_StatementReplayCap_ShouldRefuseOnlyTheNextMemberAsync(bool secondWindow, bool skip)
    {
        // Arrange
        int hooks = 0, steps = 0, secondSteps = 0;
        var builder = DocumentDatabaseEngine.CreateBuilder("frame-cap");
        builder.Functions.Add(DocumentAggregateFunction.Create<long, decimal, long>("count_frame", () => 0L,
            (n, _) => { steps++; return n + 1; }, n => n));
        builder.Functions.Add(DocumentScalarFunction.Create<decimal, decimal>("next_input",
            value => { secondSteps++; return value; }));
        await using var engine = builder.Build();
        var db = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        using var input = JsonDocument.Parse("[" + string.Join(",", Enumerable.Range(0, 1000)) + "]");
        var args = new Dictionary<string, object?> { ["rows"] = input.RootElement };
        const string first = "count_frame(x) OVER (ORDER BY x ROWS BETWEEN 999 PRECEDING AND 999 FOLLOWING)";
        // Only the final row has a member 999 rows behind it.
        const string second = "SUM(next_input(x)) OVER (ORDER BY x ROWS BETWEEN 999 PRECEDING AND 999 PRECEDING)";
        string query = "SELECT " + first + " AS a" + (secondWindow ? "," + second + " AS b" : "") + " FROM @rows AS x LIMIT 1";
        db.SkipWindowCharge = charge =>
        {
            if (charge != DocumentWindowCharge.RestartVisit) { return false; }
            hooks++;
            return skip;
        };

        // Act / Assert
        try
        {
            if (secondWindow && !skip)
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, args, CancellationToken.None));
                var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Code.ShouldBe("CD05024");
                diagnostic.Start.ShouldNotBeNull();
            }
            else
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, args, CancellationToken.None);
                int seen = 0;
                await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { row.GetInt64(0).ShouldBe(1000L); seen++; }
                seen.ShouldBe(1);
            }
            hooks.ShouldBe(secondWindow ? 1_000_001 : 1_000_000);
            steps.ShouldBe(1_000_000);
            secondSteps.ShouldBe(secondWindow && skip ? 1 : 0);
        }
        finally { db.SkipWindowCharge = null; }
    }
}
