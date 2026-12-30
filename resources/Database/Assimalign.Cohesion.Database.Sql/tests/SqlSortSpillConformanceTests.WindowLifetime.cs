using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - One 8000-row window partition spools with either an explicit or an empty partition key (#1789)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_WindowOversizedPartition_ShouldPreserveArchivedRows(bool partitioned)
    {
        // Arrange: b135bfb6 refused both at this grant. At 16 MiB it returned
        // ids 0..7999 in input order with the corresponding one-based ROW_NUMBER.
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("window-large-partition", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session, 8000);
        string clause = partitioned ? "PARTITION BY 0 ORDER BY id" : "";
        string sql = $"SELECT id,ROW_NUMBER() OVER({clause}) FROM t";

        // Act
        await using (var set = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token))
        {
            var rows = await Rows(set, token);

            // Assert
            rows.Length.ShouldBe(8000);
            rows.Select(row => (int)row.Cells[0]!).ShouldBe(Enumerable.Range(0, 8000));
            rows.Select(row => (long)row.Cells[1]!).ShouldBe(Enumerable.Range(1, 8000).Select(i => (long)i));
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(8000);
        }
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An oversized partition stops at the archived millionth recomputation visit (#1789)")]
    public async Task ExecuteAsync_OversizedWindowRecomputation_ShouldKeepVisitCap()
    {
        // Arrange: b135bfb6 refused CS05079 here before its first visit. At 16 MiB
        // it counted exactly one million transitions before reporting CS05084.
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("window-partition-cap", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session, 1414);
        const string sql = "SELECT window_sum(id) OVER(PARTITION BY 0 ORDER BY id ROWS UNBOUNDED PRECEDING) FROM t LIMIT 1";

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: token));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05084");
        failure.Diagnostics[0].Message.ShouldBe("Window frame recomputation exceeded the statement limit of 1000000 input visits.");
        session.LastStatementMetrics!.WindowFrameWorkVisits.ShouldBe(1000000);
        session.LastStatementMetrics.RecordsExamined.ShouldBe(1414);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Closing the session or engine during a spilled window releases unregistered stage runs (#1789)")]
    [InlineData(false, "window-keys")] [InlineData(true, "window-keys")]
    [InlineData(false, "window-partition-sealed")] [InlineData(true, "window-partition-sealed")]
    public async Task ExecuteAsync_WindowOwnerStops_ShouldReleaseStageRuns(bool engineClose, string phaseToClose)
    {
        // Arrange
        await using var engine = await CreateWindowAsync("window-owner-close", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync(); await Seed(session);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        Task closing = Task.CompletedTask; bool exercised = false;
        long closedBytes = -1;
        int closedFiles = -1;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != phaseToClose || exercised) { return; }
            exercised = true; closing = engineClose ? engine.DisposeAsync().AsTask() : session.DisposeAsync().AsTask();
            if (!engineClose && phaseToClose == "window-partition-sealed")
            {
                // Sample with the query still stopped inside the observer. Disposal
                // must close the statement even if evaluation never resumes.
                closing.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                closedBytes = TempBytes(engine.TempSpace!);
                closedFiles = Files(engine);
            }
        };
        try
        {
            // Act
            var failure = await Record.ExceptionAsync(async () =>
            { await using var result = (DatabaseResultSet)await session.ExecuteAsync(phaseToClose == "window-keys"
                ? "SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY id) FROM t"
                : "SELECT id,ROW_NUMBER() OVER(PARTITION BY 0 ORDER BY id) FROM t LIMIT 1"); });
            await closing.WaitAsync(TimeSpan.FromSeconds(30));
            // Assert
            exercised.ShouldBeTrue(); failure.ShouldNotBeNull();
            (failure is OperationCanceledException or ObjectDisposedException).ShouldBeTrue();
            if (!engineClose && phaseToClose == "window-partition-sealed")
            { closedBytes.ShouldBe(0); closedFiles.ShouldBe(0); }
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The session closes a shared partition statement until its last nested stage detaches (#1789)")]
    public async Task DisposeAsync_NestedWindowPartitionStages_ShouldRetainOuterRegistration()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("window-nested-ownership", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        using var statement = engine.TempSpace!.CreateStatement(65536);
        using var run = statement.CreateRun(token);
        run.Append([1], token);
        run.Seal(token);
        var outer = SqlSpillLifetime.AttachStatement(session, statement);
        var inner = SqlSpillLifetime.AttachStatement(session, statement);
        using var other = engine.TempSpace.CreateStatement(65536);
        var separate = SqlSpillLifetime.AttachStatement(session, other);

        // Act
        separate.DetachStatement(other);
        separate.DetachStatement(other);
        inner.DetachStatement(statement);
        await session.DisposeAsync();

        // Assert
        TempBytes(engine.TempSpace).ShouldBe(0);
        Files(engine).ShouldBe(0);
        Should.Throw<ObjectDisposedException>(() => statement.CreateRun(token));
        Should.Throw<ObjectDisposedException>(() => SqlSpillLifetime.AttachStatement(session, statement));
        outer.DetachStatement(statement);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Damaged window sorted input raises located CK05004 and releases every stage owner (#1789)")]
    public async Task ExecuteAsync_WindowRunDamage_ShouldKeepDatabaseOnline()
    {
        // Arrange
        await using var engine = await CreateWindowAsync("window-damage", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync(); await Seed(session);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        bool armed = false, injected = false;
        SqlRowCollector.ObserveSpill = phase => { if (phase == "window-keys") { armed = true; } };
        BeforeRead(engine.TempSpace!, () =>
        {
            if (!armed || injected) { return; }
            var run = StatementRuns(engine.TempSpace!).First(run => run.IsSealed && run.RecordCount > 0);
            System.IO.RandomAccess.Write(Handle(run), new byte[] { 255 }, 0); injected = true;
        });
        try
        {
            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY id) FROM t"));
            // Assert
            injected.ShouldBeTrue(); failure.Diagnostics[0].Code.ShouldBe("CK05004"); failure.Diagnostics[0].Start.ShouldNotBeNull();
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0); engine.OfflineDatabases.ShouldBeEmpty();
        }
        finally { SqlRowCollector.ObserveSpill = null; BeforeRead(engine.TempSpace!, null); }
        (await session.ExecuteAsync("SELECT 1")).Status.ShouldBe(DatabaseResultStatus.Success);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Damaged indexed window rows and positions release the partition and preserve the database (#1789)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WindowPartitionDamage_ShouldCloseBothRuns(bool damageIndex)
    {
        // Arrange. The two new runs are the only sealed runs of partition length
        // after the single sorted input has been fully consumed.
        var token = CancellationToken.None;
        await using var engine = await CreateWindowAsync("window-partition-damage", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(session);
        bool damaged = false;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != "window-partition-sealed") { return; }
            var run = StatementRuns(engine.TempSpace!).Single(run => run.IsSealed && run.RecordCount == 4000 &&
                (run.MaximumRecordLength == sizeof(long)) == damageIndex);
            System.IO.RandomAccess.Write(Handle(run), new byte[] { 255 }, 0);
            damaged = true;
        };
        try
        {
            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
                "SELECT id,ROW_NUMBER() OVER(PARTITION BY 0 ORDER BY id) FROM t LIMIT 1", cancellationToken: token));

            // Assert
            damaged.ShouldBeTrue();
            failure.Diagnostics[0].Code.ShouldBe("CK05004");
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
            engine.OfflineDatabases.ShouldBeEmpty();
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window stage runs consume no client result slots and ANALYZE reports their spills (#1789)")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY k) FROM t LIMIT 1")]
    [InlineData("SELECT t.id,ROW_NUMBER() OVER(PARTITION BY t.id%100 ORDER BY t.k) FROM t CROSS JOIN u LIMIT 1")]
    [InlineData("SELECT id,COUNT(*),ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY COUNT(*)) FROM t GROUP BY id LIMIT 1")]
    [InlineData("SELECT id,ROW_NUMBER() OVER(PARTITION BY 0 ORDER BY id) FROM t LIMIT 1")]
    public async Task ExecuteAsync_WindowStageRuns_ShouldNotUseResultSlots(string sql)
    {
        // Arrange
        await using var engine = await CreateWindowAsync("window-slots", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync(); await Seed(session);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        var held = new List<DatabaseResultSet>();
        try
        {
            for (int i = 0; i < SqlSpillLifetime.MaximumResultsPerSession; i++)
            { held.Add((DatabaseResultSet)await session.ExecuteAsync("SELECT id,k FROM t ORDER BY id DESC")); }
            long before = TempBytes(engine.TempSpace!);
            // Act
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql))
            {
                var row = (await Rows(result)).ShouldHaveSingleItem();
                if (sql.Contains("PARTITION BY 0", StringComparison.Ordinal)) { row.Cells.ShouldBe(new object?[] { 0, 1L }); }
                result.ShouldBeOfType<SqlMaterializedResultSet>();
            }
            await using var explained = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN ANALYZE " + sql);
            // Assert
            var planRows = await Rows(explained);
            planRows.Any(row => Equals(row.Cells[2], "WindowAgg") && row.Cells.Any(cell => cell is string detail && detail.Contains("spilled_bytes=",StringComparison.Ordinal) && detail.Contains("spill_runs=",StringComparison.Ordinal))).ShouldBeTrue();
            if (sql.Contains("PARTITION BY 0", StringComparison.Ordinal))
            {
                // b135bfb6 refused CS05079 at this grant. At 16 MiB this exact
                // statement, with eight outstanding results, returned (0, 1).
                var window = planRows.Single(row => Equals(row.Cells[2], "WindowAgg"));
                ((string)window.Cells[5]!).ShouldStartWith("partition=0; order=id ASC NULLS FIRST; frames=ROW_NUMBER:RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW (default); frame_visits=0; transitions=0; inverse_transitions=0; boundary_visits=0; functions=ROW_NUMBER; sort_shared=false; sort_count=1; spilled_bytes=");
                ((string)window.Cells[5]!).ShouldContain("spill_merge_passes=", Case.Sensitive);
                window.Cells[7].ShouldBe(4000L);
                planRows.Count(row => row.Cells[5] is string detail && detail.Contains("spilled_bytes=", StringComparison.Ordinal)).ShouldBe(1);
                session.LastStatementMetrics!.RecordsExamined.ShouldBe(4000);
            }
            TempBytes(engine.TempSpace!).ShouldBe(before);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
        finally { foreach (var result in held) { await result.DisposeAsync(); } }
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window spill cancellation releases input, keys, partition output and ordinal runs (#1789)")]
    [InlineData("window-input")] [InlineData("window-keys")] [InlineData("window-output")] [InlineData("window-ordinal")]
    [InlineData("partition")] [InlineData("read")] [InlineData("write")]
    public async Task ExecuteAsync_WindowCancellation_ShouldReleaseStageRuns(string point)
    {
        // Arrange
        await using var engine = await CreateWindowAsync("window-cancel", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync(); await Seed(session);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        using var cancellation = new CancellationTokenSource(); bool exercised = false, sorting = false;
        void Cancel() { exercised = true; cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (point == "window-keys" && phase == "window-key-sorting" || point == "window-ordinal" && phase == "window-ordinal-sorting")
            { sorting = true; }
            if (point is not ("window-keys" or "window-ordinal") && phase == point) { Cancel(); }
        };
        SqlRowCollector.ObserveBuffer = (phase, _) =>
        { if (sorting && phase == "window-decoded" || point == "partition" && phase == "window-partition") { Cancel(); } };
        if (point == "read") { BeforeRead(engine.TempSpace!, Cancel); }
        if (point == "write") { BeforeWrite(engine.TempSpace!, Cancel); }
        try
        {
            // Act / Assert
            await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(
                "SELECT id,LAG(k) OVER(PARTITION BY id%100 ORDER BY id) FROM t", cancellationToken: cancellation.Token));
            exercised.ShouldBeTrue(); TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; SqlRowCollector.ObserveBuffer = null; BeforeRead(engine.TempSpace!, null); BeforeWrite(engine.TempSpace!, null); }
        (await session.ExecuteAsync("SELECT 1")).Status.ShouldBe(DatabaseResultStatus.Success);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Window spill keeps the first key/argument error and the exact visit-cap refusal (#1789)")]
    [InlineData("SELECT ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY fails_on(id)),LAG(stamp(id)) OVER(PARTITION BY id%73 ORDER BY id) FROM t", false)]
    [InlineData("SELECT LAG(fails_on(id)) OVER(PARTITION BY id%100 ORDER BY id),ROW_NUMBER() OVER(PARTITION BY id%73 ORDER BY stamp(id)) FROM t", false)]
    [InlineData("SELECT window_sum(id) OVER(PARTITION BY id%100 ORDER BY id ROWS UNBOUNDED PRECEDING) FROM t", true)]
    public async Task ExecuteAsync_WindowFailure_ShouldMatchFittingFailure(string sql, bool workCap)
    {
        // Arrange
        var outcomes = new List<(string?, string, long, long, string)>();
        for (int index = 0; index < 2; index++)
        {
            var calls = new List<long>();
            var builder = SqlDatabaseEngine.CreateBuilder("window-failure");
            builder.Options.TempDirectory = System.IO.Path.Combine(_root, "window-failure-" + index);
            builder.Options.StatementMemoryBudget = index == 0 ? 67108864 : 262144;
            builder.Options.StatementTempSpaceQuota = 134217728;
            builder.Functions.Add(SqlScalarFunction.Create("stamp", (long v) => { calls.Add(v); return v; }));
            builder.Functions.Add(SqlScalarFunction.Create("fails_on", (long v) =>
            { calls.Add(-v - 1); if (v == 317) { throw new InvalidOperationException("window argument failed"); } return v; }));
            builder.Functions.Add(SqlAggregateFunction.Create<long,int,long>("window_sum", () => 0, (s,v) => s+v, s => s));
            await using var engine = await builder.BuildAsync();
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            session.Database.Catalog.ForceRowWindowsForTest = true;
            await Seed(session, workCap ? 15000 : 4000);
            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
            // Assert
            var metrics = session.LastStatementMetrics!;
            outcomes.Add((failure.Diagnostics[0].Code, failure.Message, metrics.RecordsExamined, metrics.WindowFrameWorkVisits, string.Join(',', calls)));
            if (workCap) { failure.Diagnostics[0].Code.ShouldBe("CS05084"); metrics.WindowFrameWorkVisits.ShouldBe(1000000); }
            metrics.HashMemoryBytes.ShouldBe(0); metrics.PlainSelectMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
        }
        outcomes[1].ShouldBe(outcomes[0]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Window stage close failure preserves the computed result and releases every file (#1789)")]
    public async Task ExecuteAsync_WindowConsumedCloseFailure_ShouldKeepResult()
    {
        // Arrange
        await using var engine = await CreateWindowAsync("window-close", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync(); await Seed(session);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        bool injected = false;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != "window-ordinal" || injected) { return; }
            foreach (var run in StatementRuns(engine.TempSpace!).Where(run => run.IsSealed).ToArray())
            { RunFile(run) = new FailedCloseStream(RunFile(run).SafeFileHandle); injected = true; }
        };
        try
        {
            // Act
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,ROW_NUMBER() OVER(PARTITION BY id%100 ORDER BY id) FROM t"))
            {
                // Assert
                var rows = await Rows(result); rows.Length.ShouldBe(4000);
                rows.Select(row => row.Cells[0]).ShouldBe(Enumerable.Range(0,4000).Cast<object?>());
            }
            injected.ShouldBeTrue(); TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
        }
        finally { SqlRowCollector.ObserveSpill = null; }
    }
}
