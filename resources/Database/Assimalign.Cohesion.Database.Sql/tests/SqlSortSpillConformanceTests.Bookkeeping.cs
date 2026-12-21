using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Spool handoff keeps the prefix, refused row and suffix once and owner close reclaims an abandoned result (#1872)")]
    [InlineData("SELECT id FROM t", "output-drained", 0, 4000)]
    [InlineData("SELECT id FROM t ORDER BY id DESC", "arena", 3999, 4000)]
    [InlineData("SELECT t.id FROM u CROSS JOIN t", "join-inner", 0, 4000)]
    [InlineData("SELECT stamp(t.id) FROM t CROSS JOIN u", "output-drained", 0, 4000)]
    [InlineData("SELECT stamp(id) FROM t ORDER BY id DESC", "staged-drained", 3999, 4000)]
    [InlineData("SELECT id FROM t UNION ALL SELECT id+4000 FROM t", "set-operation", 0, 8000)]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY id) FROM t", "window-input", 0, 4000)]
    [InlineData(recursiveDelivery, "recursive-append", 1, 4096)]
    public async Task ExecuteAsync_MidStatementSpill_ShouldKeepRowsAndReclaimAbandonedResult(string sql, string phase, int first, int count)
    {
        // Arrange
        await using var engine = await CreateWindowAsync("abandoned", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        var phases = new HashSet<string>();
        SqlRowCollector.ObserveSpill = name => phases.Add(name);
        SqlRowCollector.ObserveBuffer = (name, _) => phases.Add(name);
        try
        {
            // Act. Leave the result undisposed after checking every delivered position.
            await ReadAndAbandonAsync();
            phases.ShouldContain(phase);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBeGreaterThan(0);
            Files(engine).ShouldBeGreaterThan(0);
            if (first == 0) { await session.DisposeAsync(); }
            else { await engine.DisposeAsync(); }

            // Assert
            TempBytes(engine.TempSpace!).ShouldBe(0);
            Files(engine).ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; SqlRowCollector.ObserveBuffer = null; }

        async Task ReadAndAbandonAsync()
        {
            var result = (await session.ExecuteAsync(sql)).ShouldBeOfType<SqlSpilledResultSet>();
            int index = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None))
            {
                int expected = first == count - 1 ? first - index : first + index;
                Convert.ToInt32(row.GetValue(0), CultureInfo.InvariantCulture).ShouldBe(expected);
                index++;
            }
            index.ShouldBe(count);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A fitting SQL function runs while its caller spools and a spilled subquery leaves a fitting outer result (#1872)")]
    public async Task ExecuteAsync_NestedSpills_ShouldKeepEachBufferIndependent()
    {
        // Arrange
        await using var engine = await Create("nested-state", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        await session.ExecuteAsync("CREATE FUNCTION read_one() RETURNS INT STABLE RETURN (SELECT id FROM u)");

        // Act. The late predicate invokes a scalar subplan after the output prefix drains.
        await using (var outer = (await session.ExecuteAsync("SELECT id FROM t WHERE id<3900 OR read_one()=1")).ShouldBeOfType<SqlSpilledResultSet>())
        {
            int index = 0;
            await foreach (var row in outer.GetRowsAsync()) { row.GetInt32(0).ShouldBe(index++); }
            index.ShouldBe(4000);
        }

        // Assert. The ordered EXISTS body must spill, but only the single outer row escapes.
        await using var fitting = (await session.ExecuteAsync("SELECT id,EXISTS (SELECT id FROM t ORDER BY id DESC) FROM u ORDER BY id"))
            .ShouldBeOfType<SqlMaterializedResultSet>();
        fitting.Rows.ShouldHaveSingleItem().ShouldBe(new object?[] { 1, true });
        SqlSortSpillMetrics.For(session.LastStatementMetrics!)!.Runs.ShouldBeGreaterThan(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A fitting statement cannot inherit or disturb a live spilled cursor (#1872)")]
    public async Task GetRowsAsync_OpenSpilledCursor_ShouldSurviveFittingStatement()
    {
        // Arrange
        await using var engine = await Create("cursor-state", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        await using var result = (await session.ExecuteAsync("SELECT id FROM t ORDER BY id DESC")).ShouldBeOfType<SqlSpilledResultSet>();
        await using var cursor = result.GetRowsAsync().GetAsyncEnumerator();
        (await cursor.MoveNextAsync()).ShouldBeTrue();
        cursor.Current.GetInt32(0).ShouldBe(3999);
        var owner = session.LastStatementMetrics!;

        // Act
        await using var other = (await session.ExecuteAsync("SELECT id FROM u ORDER BY id")).ShouldBeOfType<SqlMaterializedResultSet>();

        // Assert
        other.Rows.ShouldHaveSingleItem()[0].ShouldBe(1);
        session.LastStatementMetrics!.Spill.ShouldBeNull();
        owner.Spill.ShouldNotBeNull();
        int next = 3998;
        while (await cursor.MoveNextAsync()) { cursor.Current.GetInt32(0).ShouldBe(next--); }
        next.ShouldBe(-1);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A parallel fitting session stays independent during a sort handoff (#1872)")]
    public async Task ExecuteAsync_ParallelSessions_ShouldIsolateSpillState()
    {
        // Arrange
        await using var engine = await Create("parallel-state", 262144);
        var database = await engine.CreateDatabaseAsync("db");
        await using var a = await database.CreateSessionAsync();
        await using var b = await database.CreateSessionAsync();
        await Seed(a);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != "arena") { return; }
            ready.TrySetResult();
            resume.Wait(timeout.Token);
        };
        try
        {
            // Act
            var spilling = Task.Run(async () =>
            {
                await using var result = (await a.ExecuteAsync("SELECT id FROM t ORDER BY id", cancellationToken: timeout.Token))
                    .ShouldBeOfType<SqlSpilledResultSet>();
                return (await Rows(result, timeout.Token)).Length;
            }, timeout.Token);
            try
            {
                await ready.Task.WaitAsync(timeout.Token);
                await using var fitting = (await b.ExecuteAsync("SELECT id FROM u UNION ALL SELECT id FROM u", cancellationToken: timeout.Token))
                    .ShouldBeOfType<SqlMaterializedResultSet>();
                fitting.Rows.Count.ShouldBe(2);
                b.LastStatementMetrics!.Spill.ShouldBeNull();
            }
            finally { resume.Set(); }

            // Assert
            (await spilling).ShouldBe(4000);
            a.LastStatementMetrics!.Spill.ShouldNotBeNull();
            TempBytes(engine.TempSpace!).ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CTAS checks copy credit once across fixed-buffer and per-record refusals (#1872)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RepeatedCopyRefusals_ShouldWalkPlanOnce(bool temp)
    {
        // Arrange. 4,096 null rows at 64 bytes leave no room even for the list.
        // Releasing a null payload cannot make any of the 4,096 record reservations fit.
        await using var engine = temp ? await Create("copy-state", 262144)
            : SqlDatabaseEngine.Create("copy-state", new() { StatementMemoryBudget = 262144 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 4096);
        int walks = 0;
        long admitted = 0;
        SqlPlanExecutor.TableAsCopyCreditChecked = () => walks++;
        SqlPlanExecutor.TableAsSourceAdmitted = bytes => admitted = bytes;
        try
        {
            // Act
            (await session.ExecuteAsync("CREATE TABLE small AS SELECT id FROM u")).AffectedCount.ShouldBe(1);
            walks.ShouldBe(0);
            var copy = await session.ExecuteAsync("CREATE TABLE copied AS SELECT CAST(NULL AS INT) AS n FROM t");

            // Assert
            admitted.ShouldBe(262144);
            walks.ShouldBe(1);
            copy.Status.ShouldBe(DatabaseResultStatus.Success);
            copy.AffectedCount.ShouldBe(4096);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            await using var check = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*),COUNT(n) FROM copied");
            (await Rows(check)).ShouldHaveSingleItem().Cells.ShouldBe(new object?[] { 4096L, 0L });
        }
        finally { SqlPlanExecutor.TableAsCopyCreditChecked = null; SqlPlanExecutor.TableAsSourceAdmitted = null; }
    }
}
