using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlDistinctOnExecutionTests : IDisposable
{
    private const long grant = 262144;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sql-distinct-on-" + Guid.NewGuid().ToString("N"));

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON over an ordered index stops at the requested group")]
    public async Task ExecuteAsync_OrderedIndexScan_ShouldStopAfterRequestedGroups()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("distinct-index", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session, 512);
        await session.ExecuteAsync("CREATE INDEX ix ON t(k,id DESC)");
        const string sql = "SELECT DISTINCT ON (k) id FROM t ORDER BY k,id DESC LIMIT 2 OFFSET 1";

        // Act
        var rows = await RowsAsync(session, sql);
        var metrics = session.LastStatementMetrics!;
        var explain = await RowsAsync(session, "EXPLAIN ANALYZE " + sql);

        // Assert
        rows.Select(row => row[0]).ShouldBe([7, 11]);
        metrics.PeakOrderedRows.ShouldBe(0);
        metrics.RecordsExamined.ShouldBe(9);
        var access = explain.Single(row => Equals(row[2], "OrderedIndexScan"));
        ((string)access[5]!).ShouldContain("sort_removed=true");
        access[7].ShouldBe(9L);
        var filter = explain.Single(row => Equals(row[2], "DistinctOn"));
        ((string)filter[5]!).ShouldContain("rows_in=9");
        ((string)filter[5]!).ShouldContain("groups_out=3");
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON spills its full sort under the statement grant")]
    public async Task ExecuteAsync_ExternalSort_ShouldBoundPeakAndReleaseTemp()
    {
        // Arrange
        await using var engine = await SpillEngineAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session, 4000);

        // Act
        var rows = await RowsAsync(session, "SELECT DISTINCT ON (k) id FROM t ORDER BY k,id DESC LIMIT 3 OFFSET 9");

        // Assert
        rows.Select(row => row[0]).ShouldBe([39, 43, 47]);
        var metrics = session.LastStatementMetrics!;
        metrics.RecordsExamined.ShouldBe(4000);
        SqlSortSpillMetrics.For(metrics).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        metrics.PeakHashMemoryBytes.ShouldBeGreaterThan(0);
        AssertReleased(session);
        Directory.GetFiles(engine.TempSpace!.DirectoryPath, "*.ctmp").ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A staged join spill preserves hidden CHAR keys and the chosen spelling")]
    public async Task ExecuteAsync_StagedJoinWithHiddenCharacterKey_ShouldPreserveGroupIdentity()
    {
        // Arrange
        await using var engine = await SpillEngineAsync(tempQuota: 64L * 1024 * 1024);
        var database = await engine.CreateDatabaseAsync("db");
        database.Definitions.ForceSelectRetentionBasePath = true;
        await using var session = await database.CreateSessionAsync();
        await SeedAsync(session, 4000);
        await session.ExecuteAsync("CREATE TABLE one(x INT)");
        await session.ExecuteAsync("INSERT INTO one VALUES (1)");
        const string key = "(CASE WHEN id % 2 = 0 THEN CAST('a' AS CHAR(120)) ELSE CAST('A' AS CHAR(125)) END) COLLATE case_insensitive";
        bool staged = false;
        List<object?[]> actual;

        // Act
        try
        {
            SqlRowCollector.ObserveSpill = phase => staged |= phase == "staged-sort";
            actual = await RowsAsync(session, $"SELECT DISTINCT ON ({key}) id,{key} AS spelling " +
                $"FROM t CROSS JOIN one ORDER BY {key},id DESC");
        }
        finally { SqlRowCollector.ObserveSpill = null; }

        // Assert
        staged.ShouldBeTrue();
        var winner = actual.ShouldHaveSingleItem();
        winner[0].ShouldBe(3999);
        winner[1].ShouldBe("A".PadRight(125));
        AssertReleased(session);
        Directory.GetFiles(engine.TempSpace!.DirectoryPath, "*.ctmp").ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON over a correlated projection and a recursive CTE consumes the completed rows")]
    public async Task ExecuteAsync_CorrelatedAndRecursiveInputs_ShouldRetainFirstRows()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("distinct-subqueries", new() { StatementMemoryBudget = grant });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session, 12);
        const string correlated = "SELECT DISTINCT ON (g) (SELECT q.k FROM t q WHERE q.id=t.id) AS g,t.id " +
            "FROM t ORDER BY g,t.id DESC LIMIT 2 OFFSET 1";
        const string recursive = "WITH RECURSIVE r(n) AS (SELECT 0 UNION ALL SELECT n+1 FROM r WHERE n<9) " +
            "SELECT DISTINCT ON (n%2) n FROM r ORDER BY n%2,n DESC";

        // Act / Assert
        (await RowsAsync(session, correlated)).Select(row => row[1]).ShouldBe([7, 11]);
        AssertReleased(session);
        (await RowsAsync(session, recursive)).Select(row => row[0]).ShouldBe([8L, 9L]);
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON uses the sort's last qualifying collation after a correlated WHERE rejection")]
    public async Task ExecuteAsync_DeferredCollationWithRejectedTail_ShouldGroupUnderTheSortCollation()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("distinct-deferred", new() { StatementMemoryBudget = grant });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(id INT,name TEXT)");
        await session.ExecuteAsync("INSERT INTO t VALUES (1,'a'),(2,'A'),(3,'c')");
        const string key = "('x' IN (SELECT u.name COLLATE case_insensitive FROM t u WHERE u.id=t.id)) || name";

        // Act
        var rows = await RowsAsync(session, $"SELECT DISTINCT ON ({key}) id FROM t WHERE id<3");

        // Assert
        rows.ShouldHaveSingleItem()[0].ShouldBe(1);
        AssertReleased(session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - DISTINCT ON refuses an unadmitted previous key and its mutant misses the refusal")]
    public async Task ExecuteAsync_PreviousKeyReservation_ShouldRefuseUnlessSkipped()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("distinct-key", new() { StatementMemoryBudget = grant });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session, 16);
        await session.ExecuteAsync("CREATE INDEX ix ON t(k,id DESC)");
        const string sql = "SELECT DISTINCT ON (k) id FROM t ORDER BY k,id DESC LIMIT 2";

        // Act / Assert
        foreach (bool skip in new[] { false, true })
        {
            bool fired = false, admitted = false;
            long held = 0;
            SqlStatementMetrics? ledger = null;
            try
            {
                SqlPlanExecutor.SkipDistinctOnReservation = (site, metrics) =>
                {
                    if (site == "previous-key" && !fired)
                    {
                        fired = true;
                        ledger = metrics;
                        held = grant - metrics.HashMemoryBytes;
                        metrics.ReservePlainSelectMemory(held, grant);
                        return skip;
                    }
                    if (site == "previous-key.admitted" && held > 0)
                    {
                        admitted = true;
                        metrics.ReleasePlainSelectMemory(held);
                        held = 0;
                    }
                    return false;
                };
                DatabaseException? refusal = null;
                try { await RowsAsync(session, sql); }
                catch (DatabaseException failure) { refusal = failure; }
                void RequireBudgetRefusal() =>
                    refusal.ShouldNotBeNull().Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
                if (skip) { Record.Exception(RequireBudgetRefusal).ShouldBeOfType<ShouldAssertException>(); }
                else { RequireBudgetRefusal(); }
            }
            finally
            {
                SqlPlanExecutor.SkipDistinctOnReservation = null;
                ledger?.ReleasePlainSelectMemory(held);
            }
            fired.ShouldBeTrue();
            admitted.ShouldBe(skip);
            AssertReleased(session);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cancellation while DISTINCT ON filters a spilled run releases the key, cursor and output")]
    public async Task ExecuteAsync_CanceledSpillFilter_ShouldReleaseEveryOwner()
    {
        // Arrange
        await using var engine = await SpillEngineAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedAsync(session, 4000);
        using var cancel = new CancellationTokenSource();
        int groups = 0;

        // Act
        try
        {
            SqlPlanExecutor.SkipDistinctOnReservation = (site, _) =>
            {
                if (site == "previous-key.admitted" && ++groups == 12) { cancel.Cancel(); }
                return false;
            };
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync("SELECT DISTINCT ON (k) id FROM t ORDER BY k,id DESC", cancellationToken: cancel.Token));
        }
        finally { SqlPlanExecutor.SkipDistinctOnReservation = null; }

        // Assert
        groups.ShouldBe(12);
        SqlSortSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Runs.ShouldBeGreaterThan(0);
        AssertReleased(session);
        Directory.GetFiles(engine.TempSpace!.DirectoryPath, "*.ctmp").ShouldBeEmpty();
        (await RowsAsync(session, "SELECT 1")).Single()[0].ShouldBe(1L);
    }

    private Task<SqlDatabaseEngine> SpillEngineAsync(long? tempQuota = null)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("distinct-spill");
        builder.Options.TempDirectory = _directory;
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = tempQuota;
        return builder.BuildAsync().AsTask();
    }

    private static async Task SeedAsync(SqlDatabaseSession session, int count)
    {
        await session.ExecuteAsync("CREATE TABLE t(k INT,id INT)");
        for (int start = 0; start < count; start += 256)
        {
            var values = Enumerable.Range(start, Math.Min(256, count - start)).Select(id => $"({id / 4},{id})");
            await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', values));
        }
    }

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync())
        { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
        return rows;
    }

    private static void AssertReleased(SqlDatabaseSession session)
    {
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }
}
