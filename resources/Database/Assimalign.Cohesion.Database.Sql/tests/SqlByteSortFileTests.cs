using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlByteSortFileTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - An exact change of numeric width can first occur in an appended run")]
    public async Task TakeSpilled_NarrowerNumber_ShouldUseTheSameComparisonBytes()
    {
        // Arrange
        const int grant = 196608;
        await using var query = new SqlByteSortCase(true, grant);
        await query.SeedAsync(1);
        var key = SqlByteSortCase.Key(DatabaseType.Int64, slot: -1);
        var metrics = new SqlStatementMetrics();
        using var collector = new SqlRowCollector([key], null, null, null, default, metrics, grant, catalog: query.Catalog);
        const int count = 5000;

        // Act
        for (int i = 0; i < count; i++)
        {
            var keys = collector.Keys();
            keys[0] = collector.HasSpilled ? (object)(i % 11) : (long)(i % 11);
            collector.Add([i], keys, query.Session);
        }
        collector.HasSpilled.ShouldBeTrue();
        int[] rows = new int[count];
        int index = 0;
        await using (var result = collector.TakeSpilled([], 0, -1))
        {
            await foreach (var row in result.GetRowsAsync()) { rows[index++] = row.GetInt32(0); }
        }

        // Assert
        index.ShouldBe(count);
        rows.ShouldBe(Enumerable.Range(0, count).OrderBy(i => i % 11));
        metrics.HashMemoryBytes.ShouldBe(0);
        query.AssertClean();
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Every file key keeps the sorted prefix and uses at most the reference space")]
    public async Task TakeSpilled_AllTypes_ShouldKeepStableOrderAndSize()
    {
        // Arrange
        const int grant = 196608, count = 4800;
        await using var query = new SqlByteSortCase(true, grant);
        await query.SeedAsync(1);
        foreach (var (type, values) in SqlByteSortCase.Values())
        {
            var order = SqlByteSortCase.Key(type, slot: -1);
            long previous = long.MaxValue;
            int[]? expected = null;
            foreach (bool force in new[] { true, false })
            {
                query.Catalog.ForceValueSortForTest = force;
                var metrics = new SqlStatementMetrics();
                using var collector = new SqlRowCollector([order], null, null, null, default, metrics, grant, catalog: query.Catalog);
                var rows = new int[count];

                // Act
                for (int i = 0; i < count; i++)
                {
                    var keys = collector.Keys();
                    keys[0] = values[(count - i) % values.Length];
                    if (i != 271) { collector.Add([i], keys, query.Session); continue; }
                    // A different prefix can cost an extra partially filled page
                    // even for identical keys. Hold the handoff row fixed.
                    // Refuse this row again if the order retries without cached values.
                    SqlStatementMetrics.AfterMemoryReservation = (owner, bytes) =>
                    {
                        if (!ReferenceEquals(owner, metrics) || bytes >= grant) { return; }
                        throw SqlExecutionException.StatementMemoryBudget(grant);
                    };
                    try { collector.Add([i], keys, query.Session); }
                    finally { SqlStatementMetrics.AfterMemoryReservation = null; }
                    collector.HasSpilled.ShouldBeTrue();
                }
                int index = 0;
                await using (var result = collector.TakeSpilled([], 0, -1))
                {
                    await foreach (var row in result.GetRowsAsync()) { rows[index++] = row.GetInt32(0); }
                }

                // Assert
                index.ShouldBe(count);
                long written = SqlSortSpillMetrics.For(metrics).ShouldNotBeNull().PhysicalBytes;
                written.ShouldBeLessThanOrEqualTo(previous, type.ToString());
                previous = written;
                if (expected is not null) { rows.ShouldBe(expected, type.ToString()); }
                expected = rows;
                query.AssertClean();
                metrics.HashMemoryBytes.ShouldBe(0);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Equal keys cross the sorted prefix and every appended run in encounter order")]
    public async Task ExecuteAsync_SortedPrefix_ShouldPrecedeAllLaterTies()
    {
        // Arrange
        await using var query = new SqlByteSortCase(true, 196608);
        await query.SeedAsync(4500);
        var scan = await query.RunAsync("SELECT id FROM t");
        const string sql = "SELECT id FROM t ORDER BY k NULLS LAST";

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Code.ShouldBeNull();
        actual.Written.ShouldBeGreaterThan(0);
        scan.Rows.Count.ShouldBe(4500);
        actual.Rows.Select(row => (int)row[0]!).ShouldBe(
            scan.Rows.Select(row => (int)row[0]!).OrderBy(id => id % 7 == 0 ? 11 : id % 11));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failed or cancelled suffix removes every temporary run")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_InterruptedSuffix_ShouldReleaseRuns(bool cancel)
    {
        // Arrange
        await using var query = new SqlByteSortCase(true, 196608);
        await query.SeedAsync(3000);
        using var source = new CancellationTokenSource();
        bool appended = false;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != "append") { return; }
            appended = true;
            if (cancel) { source.Cancel(); source.Token.ThrowIfCancellationRequested(); }
        };

        // Act
        try
        {
            const string sql = "SELECT id FROM t ORDER BY 10/(2999-id)";
            if (cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(async () => await query.RunAsync(sql, token: source.Token));
            }
            else { (await query.RunAsync(sql)).Code.ShouldNotBeNull(); }
        }
        finally { SqlRowCollector.ObserveSpill = null; }

        // Assert
        appended.ShouldBeTrue();
        query.AssertClean();
    }
}
