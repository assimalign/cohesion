using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Hash ordinal merge admits a wider record after reserving its source reader (#1875)")]
    public async Task ExecuteAsync_HashOrdinalRecord_ShouldReduceFanIn()
    {
        // Arrange. After reserving the reader, a 5,800-byte key no longer
        // permits sixteen merge heads. A smaller fan-in fits the same grant.
        await using var engine = await Create("hash-record-bound", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 100);
        await session.ExecuteAsync("UPDATE t SET note=@note", new System.Collections.Generic.Dictionary<string, object?> { ["note"] = new string('x', 5800) });

        // Each spilled key is unique and is partitioned once. Round-robin routing
        // pins the first-level population independently of System.HashCode's seed.
        int partition = 0;
        var partitionHash = SqlPlanExecutor.HashSpillPartitionHash;
        SqlPlanExecutor.HashSpillPartitionHash = _ => partition++ % SqlHashSpillPartitioning.Count;
        try
        {
            // Act
            RowValues[] rows;
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,COUNT(*) FROM t GROUP BY id,note"))
            { rows = await Rows(result); }

            // Assert
            rows.Length.ShouldBe(100);
            for (int i = 0; i < rows.Length; i++) { rows[i].Cells.ShouldBe(new object?[] { i, 1L }); }
            var spill = SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull();
            spill.Batches.ShouldBeGreaterThan(0); spill.Passes.ShouldBe(1); spill.Runs.ShouldBeGreaterThan(0);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
            (await session.ExecuteAsync("SELECT 1")).Status.ShouldBe(DatabaseResultStatus.Success);
        }
        finally { SqlPlanExecutor.HashSpillPartitionHash = partitionHash; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Exact sums move to files while no number of rows in the default quota can overflow them")]
    [InlineData("BIGINT", true)]
    [InlineData("DECIMAL(20,0)", true)]
    [InlineData("DECIMAL(21,0)", false)]
    public async Task ExecuteAsync_WideSumUnderDefaultQuota_ShouldSpillWhereItsTotalFits(string type, bool spills)
    {
        // Arrange: a quarter of 10 GiB holds at most 2^29 records of five bytes.
        var builder = SqlDatabaseEngine.CreateBuilder("wide-sum");
        builder.Options.StatementMemoryBudget = 262144;
        builder.Options.TempDirectory = Path.Combine(_root, "wide-sum");
        builder.Options.TempSpaceQuota = 10L * 1024 * 1024 * 1024;
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8000);
        string sql = $"SELECT id,SUM(CAST(id AS {type})) FROM t GROUP BY id";

        // Act
        if (!spills)
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
            failure.Diagnostics[0].Code.ShouldBe("CS05067");
            return;
        }
        RowValues[] rows;
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql)) { rows = await Rows(result); }

        // Assert
        rows.Length.ShouldBe(8000);
        for (int i = 0; i < rows.Length; i++) { Convert.ToInt64(rows[i].Cells[1], System.Globalization.CultureInfo.InvariantCulture).ShouldBe(i); }
        SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Hash cleanup: close failures preserve the initiating projection error and release the shared owner (#1789)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_HashCloseFailure_ShouldPreserveInitiatingError(bool projectionFails)
    {
        // Arrange
        await using var engine = await Create("hash-close", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 8000); await session.ExecuteAsync("BEGIN");
        bool injected = false;
        SqlPlanExecutor.ObserveHashSpill = (phase, _) =>
        {
            if (phase != "ordered") { return; }
            var run = System.Linq.Enumerable.First(StatementRuns(engine.TempSpace!));
            RunFile(run) = new FailedCloseStream(RunFile(run).SafeFileHandle); injected = true;
        };
        try
        {
            // Act
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
                projectionFails ? "SELECT fails_on(id-4000),COUNT(*) FROM t GROUP BY id" : "SELECT id,COUNT(*) FROM t GROUP BY id"));

            // Assert
            injected.ShouldBeTrue(); error.Diagnostics[0].Code.ShouldBe(projectionFails ? "CS05007" : "CK05005");
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            (await session.ExecuteAsync("SELECT 1")).Status.ShouldBe(DatabaseResultStatus.Success);
            await session.ExecuteAsync("COMMIT"); engine.OfflineDatabases.ShouldBeEmpty();
        }
        finally { SqlPlanExecutor.ObserveHashSpill = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Hash admission: exact fitting charges and refusal peaks remain pinned without temp space (#1789)")]
    [InlineData(false, 744, 262144, 261888, true)]
    [InlineData(false, 745, 262144, 261984, false)]
    [InlineData(true, 1170, 262144, 262080, true)]
    [InlineData(true, 1171, 262144, 262080, false)]
    [InlineData(true, 1171, 262208, 262208, false)]
    [InlineData(false, 744, 262144, 261888, true, true)]
    [InlineData(true, 1170, 262144, 262080, true, true)]
    public async Task ExecuteAsync_HashBoundary_ShouldKeepExactChargedBytes(bool distinct, int rows, long grant, long peak, bool succeeds, bool temp = false)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("hash-boundary"); builder.Options.StatementMemoryBudget = grant;
        if (temp) { builder.Options.TempDirectory = Path.Combine(_root, ".boundary"); }
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, rows);
        // Exhaust the hash input without retaining any result rows.
        string sql = distinct ? "SELECT DISTINCT id FROM t OFFSET 2000" : "SELECT id,COUNT(*) FROM t GROUP BY id OFFSET 2000";

        // Act
        if (succeeds) { await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql); (await Rows(result)).ShouldBeEmpty(); }
        else
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        }

        // Assert
        var metrics = session.LastStatementMetrics!;
        metrics.PeakHashMemoryBytes.ShouldBe(peak); metrics.HashMemoryBytes.ShouldBe(0); metrics.PlainSelectMemoryBytes.ShouldBe(0);
        SqlHashSpillMetrics.For(metrics).ShouldBeNull(); if (!temp) { engine.TempSpace.ShouldBeNull(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Hash failures preserve volatile input boundaries, first errors and access work (#1789)")]
    [InlineData("SELECT id,COUNT(*) FILTER(WHERE fails_on(id-4000)=0) FROM t GROUP BY id")]
    [InlineData("SELECT fails_on(id-4000),COUNT(*) FROM t GROUP BY fails_on(id-4000)")]
    [InlineData("SELECT id,SUM(fails_on(id-4000)) FROM t GROUP BY id")]
    [InlineData("SELECT id,COUNT(*) FROM t WHERE fails_on(id-4000)>=0 GROUP BY stamp(id)")]
    public async Task ExecuteAsync_HashFirstError_ShouldMatchCallsAndVisits(string sql)
    {
        // Arrange
        var logs = new[] { new System.Collections.Generic.List<long>(), new System.Collections.Generic.List<long>() };
        await using var aEngine = await Create("hash-error-a", 67108864, logs[0]);
        await using var bEngine = await Create("hash-error-b", 262144, logs[1]);
        await using var a = await (await aEngine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await bEngine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(a, 8000); await Seed(b, 8000);

        // Act
        var left = await Should.ThrowAsync<DatabaseException>(async () => await a.ExecuteAsync(sql));
        var right = await Should.ThrowAsync<DatabaseException>(async () => await b.ExecuteAsync(sql));

        // Assert
        right.Diagnostics[0].Code.ShouldBe(left.Diagnostics[0].Code); right.Message.ShouldBe(left.Message);
        logs[1].ShouldBe(logs[0]); b.LastStatementMetrics!.RecordsExamined.ShouldBe(a.LastStatementMetrics!.RecordsExamined);
        b.LastStatementMetrics.HashMemoryBytes.ShouldBe(0); b.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(bEngine.TempSpace!).ShouldBe(0); Files(bEngine).ShouldBe(0);
    }
}
