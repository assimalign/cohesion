using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Testing;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapPool;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapAcceptance;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Whole fitting CTAS retains fresh source and batch charges on the temp route (#1789)")]
    public async Task ExecuteAsync_TableAsFittingFrame_ShouldKeepAllocationAndChargePins()
    {
        // Arrange: measure the entire synchronous CTAS frame, including publication.
        var builder = SqlDatabaseEngine.CreateBuilder("ctas-fitting-frame");
        builder.Options.TempDirectory = Path.Combine(_root, "fitting-frame"); builder.Options.StatementMemoryBudget = 1048576;
        await using var engine = await builder.BuildAsync(); var database = await engine.CreateDatabaseAsync("db");
        database.Catalog.ForceValueSortForTest = true;
        await using var session = await database.CreateSessionAsync(); await Seed(session, 100);
        const string sql = "CREATE TABLE archive AS SELECT id,k,note FROM t ORDER BY k";
        long minimum = long.MaxValue; var peaks = new List<long>(); var admitted = new List<long>();
        long epoch = database.TableReclamation.EnterStatement();
        try
        {
            for (int i = 0; i < 10; i++) { await session.ExecuteAsync(sql); await session.ExecuteAsync("DROP TABLE archive"); }
            SqlPlanExecutor.TableAsSourceAdmitted = admitted.Add;
            // Act
            for (int round = 0; round < 3; round++)
            {
                long bytes = 0;
                for (int i = 0; i < 20; i++)
                {
                    long start = GC.GetAllocatedBytesForCurrentThread(); var pending = session.ExecuteAsync(sql);
                    bool synchronous = pending.IsCompletedSuccessfully; var result = await pending;
                    bytes += GC.GetAllocatedBytesForCurrentThread() - start;
                    synchronous.ShouldBeTrue(); result.AffectedCount.ShouldBe(100);
                    peaks.Add(session.LastStatementMetrics!.PeakHashMemoryBytes);
                    await session.ExecuteAsync("DROP TABLE archive");
                }
                minimum = Math.Min(minimum, bytes / 20);
            }
            // Assert
            admitted.ShouldAllBe(bytes => bytes == 17472); peaks.ShouldAllBe(peak => peak == 23744);
            _output.WriteLine($"CTAS_FITTING_FRAME|bytes={minimum}|admitted=17472|peak=23744");
            // The simple fitting form measured 141,736-142,016 B. This full
            // publication loop measured 194,329 B at 57500fb3f and 194,398 B at
            // the batch head. A 1.5x simple-form bound covers that frame while
            // rejecting an extra 1 MiB per CTAS on every configuration.
            minimum.ShouldBeLessThanOrEqualTo(142016L * 3 / 2);
        }
        finally { SqlPlanExecutor.TableAsSourceAdmitted = null; database.TableReclamation.ExitStatement(epoch); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CTAS rows of megabytes store their values outside the row, one row at a time, at both grants (#1789, #2156)")]
    [InlineData(393216)]
    [InlineData(524288)]
    public async Task ExecuteAsync_TableAsLargeValues_ShouldHoldOneRowAtATime(int width)
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_TableAsLargeValues_ShouldHoldOneRowAtATime, width);
            return;
        }

        // Arrange: seven RPAD columns and 24 rows, together larger than the smaller grant.
        string query = "SELECT id," + string.Join(',', Enumerable.Range(0, 7).Select(i =>
            $"RPAD(CAST(id AS TEXT),{width},'{"xyzpqrs"[i]}') AS c{i + 1}")) + " FROM t ORDER BY id";
        using var pool = new HashPoolEvents();
        using var images = new WindowPoolLease();
        foreach (long grant in new[] { 1073741824L, 67108864L })
        {
            int measurement = 0;
            var batch = new Batch(pool, _output, nameof(ExecuteAsync_TableAsLargeValues_ShouldHoldOneRowAtATime));
            var sampled = await batch.MeasureAsync($"width={width}|grant={grant}", async readHeap =>
            {
                var builder = SqlDatabaseEngine.CreateBuilder("ctas-oversized");
                builder.Options.RootPath = Path.Combine(_root, measurement++ == 0 ? "oversized-" + grant : "oversized-" + grant + "-attempt-" + measurement);
                builder.Options.StatementMemoryBudget = grant;
                builder.Options.BufferPoolCapacity = 1048576;
                await using var engine = await builder.BuildAsync();
                var database = await engine.CreateDatabaseAsync("db");
                await using var session = await database.CreateSessionAsync(); await Seed(session, 24);

                images.Drain(pool);
                long baseline = 0, peak = 0; int encoded = 0, decoded = 0, sampling = 0, samples = 0;
                using var started = new ManualResetEventSlim(); Thread? sampler = null;
                SqlPlanExecutor.TableAsSourceAdmitted = _ =>
                {
                    images.Drain(pool); baseline = readHeap(); Volatile.Write(ref sampling, 1);
                    sampler = new Thread(() =>
                    {
                        while (Volatile.Read(ref sampling) != 0)
                        { peak = Math.Max(peak, readHeap() - baseline); samples++; started.Set(); Thread.Sleep(20); }
                    }) { IsBackground = true };
                    sampler.Start(); started.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
                };
                SqlPlanExecutor.TableAsSourceReading = (_, _) => decoded++;
                SqlPlanExecutor.TableAsRecordEncoded = _ => encoded++;
                try
                {
                    // Act
                    var created = await session.ExecuteAsync("CREATE TABLE archive AS " + query);
                    Volatile.Write(ref sampling, 0); if (sampler is not null) { sampler.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue(); }
                    _output.WriteLine($"CTAS_OVERSIZED|width={width}|grant={grant}|peak={peak}|decoded={decoded}|encoded={encoded}|samples={samples}|rows={created.AffectedCount}");
                    // Assert
                    created.AffectedCount.ShouldBe(24); encoded.ShouldBe(24); samples.ShouldBeGreaterThan(0);
                    TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
                    if (grant == 67108864) { decoded.ShouldBe(24); }
                    SqlPlanExecutor.TableAsSourceReading = null; SqlPlanExecutor.TableAsRecordEncoded = null;
                    await using var stored = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*), MIN(LENGTH(c1)), MAX(LENGTH(c7)) FROM archive");
                    (await SqlT1ScalarTests.ReadAsync(stored)).ShouldHaveSingleItem().ShouldBe(new object?[] { 24L, width, width });
                    return peak;
                }
                finally { Volatile.Write(ref sampling, 0); if (sampler is not null) { sampler.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue(); } SqlPlanExecutor.TableAsSourceAdmitted = null; SqlPlanExecutor.TableAsSourceReading = null; SqlPlanExecutor.TableAsRecordEncoded = null; }
            });
            await batch.CheckAsync(() => grant == 67108864 ? [Ceiling("oversized CTAS peak", sampled.Value, grant + 553240, sampled.Term)] : [], () =>
            {
                if (grant == 67108864)
                {
                    sampled.Value.ShouldBeLessThanOrEqualTo(grant + 553240);
                }
            });
            await batch.CompleteAsync();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Completed CTAS survives counted temp close failure and next-open sweep (#1789)")]
    public async Task ExecuteAsync_TableAsCompletedCloseFailure_ShouldPublishEveryRow()
    {
        // Arrange
        string root = Path.Combine(_root, "completed-close"), leftover = "";
        bool injected = false, closed = false; int copied = 0;
        StorageTempRun? lastRun = null;
        await using (var engine = SqlDatabaseEngine.Create("completed-close", new() { RootPath = root, StatementMemoryBudget = 262144 }))
        {
            var database = await engine.CreateDatabaseAsync("db"); await using var session = await database.CreateSessionAsync(); await Seed(session);
            using var events = new EventSourceRecorder(EventSource.GetSources().Single(s => s.Name == "Assimalign.Cohesion.Database.Storage"), EventLevel.Verbose);
            SqlPlanExecutor.TableAsSourceReading = (result, _) =>
            {
                lastRun ??= Runs(Sorted(result)!)[0];
            };
            SqlPlanExecutor.TableAsStage = (phase, _) =>
            {
                if (phase != "Copied" || ++copied != 63) { return; }
                injected = true;
                // Inject after the last flush; this replacement leaves a real sweep candidate.
                var run = lastRun!; var original = RunFile(run); leftover = original.Name;
                original.Dispose();
                RunFile(run) = new TableAsFailedCloseStream(File.OpenHandle(leftover, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete), () => closed = true);
            };
            try
            {
                // Act
                (await session.ExecuteAsync("CREATE TABLE archive AS SELECT * FROM t ORDER BY id")).AffectedCount.ShouldBe(4000);
                // Assert
                injected.ShouldBeTrue(); closed.ShouldBeTrue(); copied.ShouldBe(63);
                events.Events.Count(e => e.EventId == 22 && e.Payload!.Contains("CK05005")).ShouldBe(1);
                database.Catalog.TryGetTable("dbo", "archive", out _).ShouldBeTrue();
                (await TableAsPhysicalRowsAsync(session, "archive")).Select(row => row.Cells[0]).ShouldBe(Enumerable.Range(0, 4000).Cast<object?>());
                TempBytes(engine.TempSpace!).ShouldBe(0);
                Files(engine).ShouldBe(1);
                File.Exists(leftover).ShouldBeTrue(); database.IsOffline.ShouldBeFalse();
                _output.WriteLine($"CTAS_COMPLETED_CLOSE|rows=4000|brackets={copied}|closeFailures=1|tempBytes={TempBytes(engine.TempSpace!)}|leftoverFiles={Files(engine)}");
            }
            finally { SqlPlanExecutor.TableAsSourceReading = null; SqlPlanExecutor.TableAsStage = null; }
        }
        await using var reopened = SqlDatabaseEngine.Create("completed-close-reopen", new() { RootPath = root });
        await reopened.OpenDatabaseAsync("db", CancellationToken.None);
        File.Exists(leftover).ShouldBeFalse();
        Files(reopened).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CTAS consumes source ownership after copy admission refuses, closing the fitting-source window (#1838, #1789)")]
    [InlineData(262144L, 1024, 80, 120)]
    [InlineData(67108864L, 7000, 4690, 4710)]
    public async Task ExecuteAsync_TableAsFittingWindow_ShouldCompleteEveryPoint(long grant, int width, int first, int last)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("ctas-window");
        builder.Options.RootPath = Path.Combine(_root, "window"); builder.Options.StatementMemoryBudget = grant;
        await using var engine = await builder.BuildAsync();
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db");
        database.Catalog.ForceValueSortForTest = true;
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT,note TEXT)");
        for (int start = 0; start < last; start += 100)
        { await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(start, Math.Min(100, last - start)).Select(i => $"({i},'{new string('x', width)}')"))); }
        var refused = new List<int>(); var spilled = new List<int>(); var fitting = new List<int>();
        // Act
        for (int n = first; n <= last; n++)
        {
            var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync($"CREATE TABLE archive AS SELECT * FROM t WHERE id<{n} ORDER BY id"));
            if (failure is not null)
            {
                failure.ShouldBeAssignableTo<DatabaseException>().Diagnostics[0].Code.ShouldBe("CS05067"); refused.Add(n);
                database.Catalog.TryGetTable("dbo", "archive", out _).ShouldBeFalse();
            }
            else
            {
                (SqlSortSpillMetrics.For(session.LastStatementMetrics!) is null ? fitting : spilled).Add(n);
                await session.ExecuteAsync("DROP TABLE archive");
            }
        }
        // Assert
        fitting.ShouldNotBeEmpty(); refused.ShouldBeEmpty(); spilled.ShouldNotBeEmpty();
        fitting.Concat(spilled).Order().ShouldBe(Enumerable.Range(first, last - first + 1));
        spilled[0].ShouldBe(grant == 262144 ? 114 : 4708);
        _output.WriteLine($"CTAS_WINDOW|grant={grant}|width={width}|fitsThrough={fitting[^1]}|refuses=0|spillsFrom={spilled[0]}");
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Unordered and ordered-index CTAS spool on refusal, like sorted sources (#1789)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_TableAsUnorderedSource_ShouldSpool(bool index)
    {
        // Arrange: ten grants of storable rows under three statement shapes.
        await using var engine = await Create("ctas-unspooled", 262144);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db"); await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT" + (index ? " PRIMARY KEY" : "") + ",note TEXT)");
        for (int first = 0; first < 1200; first += 100)
        { await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first, 100).Select(i => $"({i},'{new string('x', 1024)}')"))); }
        string query = index ? "SELECT * FROM t WHERE id >= 0 ORDER BY id" : "SELECT * FROM t";
        // Act / Assert
        (await session.ExecuteAsync("CREATE TABLE archive AS " + query)).AffectedCount.ShouldBe(1200);
        SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        _output.WriteLine($"CTAS_SPOOLED|index={index}|path={session.LastStatementMetrics!.AccessPath}");
        if (!index)
        {
            (await session.ExecuteAsync("CREATE TABLE sorted AS SELECT * FROM t ORDER BY id")).AffectedCount.ShouldBe(1200);
            SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
        }
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Default-grant unordered, ordered-index and sorted CTAS complete at ten grants (#1789)")]
    public async Task ExecuteAsync_TableAsDefaultGrantSources_ShouldSpool()
    {
        // Arrange: default memory and temp quotas, ten grants of the storable shape.
        const int count = 10 * 67108864 / 232;
        await using var engine = SqlDatabaseEngine.Create("ctas-default-spooled", new() { RootPath = Path.Combine(_root, "default-spooled") });
        var database = await engine.CreateDatabaseAsync("db"); await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY,note TEXT COLLATE binary)");
        for (int first = 0; first < count; first += 1000)
        { await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', Enumerable.Range(first, Math.Min(1000, count - first)).Select(i => $"({i},'xxxxxxxxxxxxxxxxxxxx')"))); }
        // Act / Assert
        foreach (var statement in new[] { "CREATE TABLE a AS SELECT * FROM t", "CREATE TABLE c AS SELECT * FROM t WHERE id >= 0 ORDER BY id" })
        {
            (await session.ExecuteAsync(statement)).AffectedCount.ShouldBe(count);
            SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
            _output.WriteLine($"CTAS_DEFAULT_SPOOLED|sql={statement}|rows={count}|path={session.LastStatementMetrics!.AccessPath}");
        }
        (await session.ExecuteAsync("CREATE TABLE b AS SELECT * FROM t ORDER BY id")).AffectedCount.ShouldBe(count);
        SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
        database.Catalog.TryGetTable("dbo", "a", out _).ShouldBeTrue(); database.Catalog.TryGetTable("dbo", "c", out _).ShouldBeTrue();
        database.Catalog.TryGetTable("dbo", "b", out _).ShouldBeTrue();
        _output.WriteLine($"CTAS_DEFAULT_SORTED|rows={count}|status=Success|grant=67108864");
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CTAS binary cells, deferred collations and mixed key families retain source refusal (#1789)")]
    [InlineData("SELECT id,app_binary(id) AS cell FROM t ORDER BY id", "CS05067")]
    [InlineData("SELECT id FROM t ORDER BY CASE WHEN id%2=0 THEN id ELSE note END", "CS02080")]
    [InlineData("SELECT id FROM t ORDER BY unproved_result(id,CAST(NULL AS BIGINT))", "CS05067")]
    [InlineData("SELECT id FROM t ORDER BY note IN (SELECT 'a' COLLATE binary)", "CS02101")]
    [InlineData("SELECT id FROM t ORDER BY note IN (SELECT 'a' COLLATE case_insensitive)", "CS05067")]
    public async Task ExecuteAsync_TableAsCodecRefusal_ShouldLeaveNoTable(string query, string code)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("ctas-codec-refusal");
        builder.Options.RootPath = Path.Combine(_root, "codec"); builder.Options.StatementMemoryBudget = 262144;
        builder.Functions.Add(SqlScalarFunction.Create("app_binary", (long value) => new byte[] { (byte)value }));
        builder.Functions.Add(new HashUnprovedResultFunction(true, text: true));
        await using var engine = await builder.BuildAsync(); var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync(); await Seed(session);
        // Act / Assert
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("CREATE TABLE archive AS " + query));
        failure.Diagnostics[0].Code.ShouldBe(code); database.Catalog.TryGetTable("dbo", "archive", out _).ShouldBeFalse();
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0); database.IsOffline.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CTAS deferred FILTER subquery refuses CS05067 without leaving a table (#1789)")]
    public async Task ExecuteAsync_TableAsDeferredSubquery_ShouldRefuseBeforeSpill()
    {
        // Arrange: groups fit; their wide sorted output crosses the source grant.
        const string query = "CREATE TABLE archive AS SELECT id%80 AS key,COUNT(*) FILTER(WHERE (SELECT u.id FROM u)=1) AS n," +
            "RPAD(CAST(id%80 AS TEXT),4000,'x') AS note FROM t GROUP BY id%80 ORDER BY key";
        foreach (long grant in new[] { 262144L, 67108864L })
        {
            await using var engine = await Create("ctas-deferred-" + grant, grant);
            var database = await engine.CreateDatabaseAsync("db"); await using var session = await database.CreateSessionAsync(); await Seed(session);
            var plan = new SqlPlanner(database.Catalog, null, database.Definitions.Functions)
                .Plan(SqlQueryRequest.FromSql(query).Statement.SqlExpression).ShouldBeOfType<SqlCreateTableAsPlan>();
            plan.Source.ShouldBeOfType<SqlSubqueryPlan>().Queries.ShouldContain(child => child.IsDeferred && !child.IsCorrelated);
            // Act / Assert
            if (grant == 262144)
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query));
                failure.Diagnostics[0].Code.ShouldBe("CS05067"); database.Catalog.TryGetTable("dbo", "archive", out _).ShouldBeFalse();
            }
            else { (await session.ExecuteAsync(query)).AffectedCount.ShouldBe(80); }
            SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldBeNull();
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0); database.IsOffline.ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CTAS source spill preserves all eight client-result slots and readers (#1789)")]
    public async Task ExecuteAsync_TableAsEightLiveResults_ShouldCompleteWithoutAffectingReaders()
    {
        // Arrange
        await using var engine = await Create("ctas-eight", 262144); var database = await engine.CreateDatabaseAsync("db");
        await using var session = await database.CreateSessionAsync(); await Seed(session);
        var results = new List<DatabaseResultSet>();
        try
        {
            for (int i = 0; i < 8; i++) { results.Add((await session.ExecuteAsync("SELECT id,k FROM t ORDER BY id")).ShouldBeOfType<SqlSpilledResultSet>()); }
            long live = TempBytes(engine.TempSpace!);
            // Act / Assert
            (await session.ExecuteAsync("CREATE TABLE archive AS SELECT id,k FROM t ORDER BY id")).AffectedCount.ShouldBe(4000);
            database.Catalog.TryGetTable("dbo", "archive", out _).ShouldBeTrue();
            TempBytes(engine.TempSpace!).ShouldBe(live);
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("SELECT id,k FROM t ORDER BY id"));
            failure.Diagnostics[0].Code.ShouldBe("CS05067");
            foreach (var result in results) { (await Rows(result)).Select(row => row.Cells[0]).ShouldBe(Enumerable.Range(0, 4000).Cast<object?>()); }
        }
        finally { foreach (var result in results) { await result.DisposeAsync(); } }
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }
}
