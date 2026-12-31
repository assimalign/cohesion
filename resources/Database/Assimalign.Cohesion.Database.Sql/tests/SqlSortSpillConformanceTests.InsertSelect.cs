using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - A target-independent INSERT pays for one batch without a spool (#1880)")]
    [InlineData("id,k", "id INT,k INT", 272)]
    [InlineData("id,RPAD(CAST(id AS TEXT),1024,'x')", "id INT,k TEXT", 2344)]
    [InlineData("id,k,RPAD(CAST(id AS TEXT),1024,'x')", "id INT,k INT,note TEXT", 2424)]
    public async Task ExecuteAsync_IndependentSource_ShouldCrossOldLimitWithoutTemp(string projection, string columns, int charge)
    {
        // Arrange
        const int grant = 262144;
        // The target lookup holds a 96-byte frame during the SELECT.
        int sourceBytes = charge == 272 ? 136 : charge == 2344 ? 2240 : 2280;
        int fit = (grant - 96) / sourceBytes;
        await using var engine = await Create("insert-source", grant, quota: 0);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT,k INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t SELECT i,i FROM generate_series(1,2000) s(i)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync($"CREATE TABLE target({columns})", cancellationToken: CancellationToken.None);
        string insert = $"INSERT INTO target SELECT {projection} FROM t";
        string materialized = insert + " WHERE NOT EXISTS (SELECT 1 FROM target WHERE id<0)";
        int writes = 0;
        BeforeWrite(engine.TempSpace!, () => writes++);

        // Act
        try
        {
            var result = await session.ExecuteAsync(insert, cancellationToken: CancellationToken.None);

            // Assert
            result.AffectedCount.ShouldBe(2000);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(Math.Max(1, grant / 64 / charge) * (long)charge);
            session.LastStatementMetrics.RecordsExamined.ShouldBe(2000);
            await session.ExecuteAsync("TRUNCATE TABLE target", cancellationToken: CancellationToken.None);
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
                $"{materialized} LIMIT {fit + 1}", cancellationToken: CancellationToken.None));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK05002");
            session.LastStatementMetrics!.RecordsExamined.ShouldBe(fit + 1);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
            session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
            (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT id FROM target")).ShouldBeEmpty();
            (await session.ExecuteAsync($"{materialized} LIMIT {fit}", cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(fit);
            long expected = Math.Min(grant, fit * sourceBytes + (charge - sourceBytes));
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(expected);
        }
        finally { BeforeWrite(engine.TempSpace!, null); }
        writes.ShouldBe(0);
        Statements(engine.TempSpace!).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT drains a spilled SELECT sort in batches (#1880)")]
    public async Task ExecuteAsync_OrderedInsert_ShouldSpillOnlyTheSort()
    {
        // Arrange
        await using var engine = await Create("insert-sort", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);
        await session.ExecuteAsync("CREATE TABLE c(id INT,k INT)", cancellationToken: CancellationToken.None);

        // Act
        var result = await session.ExecuteAsync("INSERT INTO c SELECT id,k FROM t ORDER BY k", cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(4000);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        SqlSortSpillMetrics.For(metrics).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        Statements(engine.TempSpace!).ShouldBeEmpty();
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT leaves blocking SELECT operators their spill space (#1880)")]
    [InlineData("SELECT DISTINCT id FROM t", 4000)]
    [InlineData("SELECT id FROM t GROUP BY id LIMIT 3000 OFFSET 250", 3000)]
    [InlineData("SELECT a.id FROM t a JOIN t b ON a.id=b.id", 4000)]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY id DESC) FROM t", 4000)]
    [InlineData("SELECT id FROM t UNION ALL SELECT id FROM t", 8000)]
    [InlineData("SELECT DISTINCT ON (id) id FROM t ORDER BY id", 4000)]
    public async Task ExecuteAsync_BlockingInsertSource_ShouldSpillAndReleaseOperator(string source, int count)
    {
        // Arrange
        await using var engine = await Create("insert-stage", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await session.ExecuteAsync("CREATE TABLE t(id INT,k INT)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT INTO t SELECT i,i FROM generate_series(1,4000) s(i)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE dst(id INT)", cancellationToken: CancellationToken.None);
        int writes = 0;
        BeforeWrite(engine.TempSpace!, () => writes++);

        // Act
        try
        {
            var result = await session.ExecuteAsync("INSERT INTO dst " + source, cancellationToken: CancellationToken.None);
            result.AffectedCount.ShouldBe(count);
        }
        finally { BeforeWrite(engine.TempSpace!, null); }

        // Assert
        writes.ShouldBeGreaterThan(0);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.PeakHashMemoryBytes.ShouldBeInRange(1L, 262144L);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        Statements(engine.TempSpace!).ShouldBeEmpty();
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }
}
