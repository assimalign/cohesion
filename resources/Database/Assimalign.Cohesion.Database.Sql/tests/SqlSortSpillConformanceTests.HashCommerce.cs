using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
    [Fact(DisplayName = "Cohesion Test [Sql] - Commerce hash shapes: annual aggregation, category rank and unshipped orders complete at the default grant (#1789)")]
    public async Task ExecuteAsync_CommerceHashShapes_ShouldCompleteAtDefaultGrant()
    {
        // Arrange: exact SQL shapes from cohesion-benchmarks SQL.md:775,835,915.
        // SF10 has 10m orders over the calendar and 500k products. Use a 1.5m-row
        // annual slice with 250k customers, six orders each, plus all 500k product keys.
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var builder = SqlDatabaseEngine.CreateBuilder("hash-commerce");
        builder.Options.TempDirectory = Path.Combine(_root, ".commerce");
        await using var engine = await builder.BuildAsync(guard.Token);
        await using var session = await (await engine.CreateDatabaseAsync("db", guard.Token)).CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("CREATE TABLE orders(order_id BIGINT,customer_id BIGINT,order_date TIMESTAMP,status VARCHAR(20),total NUMERIC(12,2))", cancellationToken: guard.Token);
        for (int first = 0; first < 1500000; first += 2000)
        {
            await session.ExecuteAsync("INSERT INTO orders VALUES" + string.Join(',', Enumerable.Range(first, 2000)
                .Select(i => $"({i},{i % 250000},TIMESTAMP '2025-06-01','paid',10.00)")), cancellationToken: guard.Token);
        }
        var parameters = new Dictionary<string, object?> { ["start"] = new DateTime(2025, 1, 1), ["end"] = new DateTime(2026, 1, 1) };
        const string repeat = "SELECT customer_id,COUNT(*) AS order_count,SUM(total) AS revenue FROM orders WHERE order_date>=@start AND order_date<@end GROUP BY customer_id HAVING COUNT(*)>=5 ORDER BY order_count DESC,customer_id LIMIT 100";
        var timer = Stopwatch.StartNew(); long partitioned = 0, ordered = 0;
        SqlPlanExecutor.ObserveHashSpill = (phase, _) =>
        { if (phase == "partitioned") { partitioned = timer.ElapsedTicks; } if (phase == "ordered") { ordered = timer.ElapsedTicks; } };
        try
        {
            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(repeat, parameters, guard.Token);

            // Assert
            var rows = await Rows(result, guard.Token); rows.Length.ShouldBe(100);
            rows.Select(r => r.Cells[0]).ShouldBe(Enumerable.Range(0, 100).Select(i => (object)(long)i));
            rows.ShouldAllBe(r => Equals(r.Cells[1], 6L) && Equals(r.Cells[2], 60m));
            var metrics = session.LastStatementMetrics!;
            metrics.RecordsExamined.ShouldBe(1500000); metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(67108864);
            var spill = SqlHashSpillMetrics.For(metrics).ShouldNotBeNull();
            _output.WriteLine($"COMMERCE_REPEAT|input=1500000|groups=250000|grant=67108864|peak={spill.PeakBytes}|batches={spill.Batches}|passes={spill.Passes}|runs={spill.Runs}|partition_ms={partitioned * 1000.0 / Stopwatch.Frequency:F3}|ordinal_ms={(ordered - partitioned) * 1000.0 / Stopwatch.Frequency:F3}|total_ms={timer.Elapsed.TotalMilliseconds:F3}");
        }
        finally { SqlPlanExecutor.ObserveHashSpill = null; }

        await session.ExecuteAsync("CREATE TABLE products(product_id BIGINT,category_id BIGINT)", cancellationToken: guard.Token);
        await session.ExecuteAsync("CREATE TABLE order_items(product_id BIGINT,line_total NUMERIC(12,2))", cancellationToken: guard.Token);
        await session.ExecuteAsync("CREATE TABLE shipments(order_id BIGINT)", cancellationToken: guard.Token);
        for (int first = 0; first < 800000; first += 2000)
        {
            if (first < 500000)
            {
                await session.ExecuteAsync("INSERT INTO products VALUES" + string.Join(',', Enumerable.Range(first, 2000).Select(i => $"({i},{i % 400})")), cancellationToken: guard.Token);
                await session.ExecuteAsync("INSERT INTO order_items VALUES" + string.Join(',', Enumerable.Range(first, 2000).Select(i => $"({i},1.00)")), cancellationToken: guard.Token);
            }
            await session.ExecuteAsync("INSERT INTO shipments VALUES" + string.Join(',', Enumerable.Range(first, 2000).Select(i => $"({i})")), cancellationToken: guard.Token);
        }
        string[] remaining =
        [
            "WITH revenues AS (SELECT p.category_id,p.product_id,SUM(i.line_total) AS revenue FROM products p INNER JOIN order_items i ON p.product_id=i.product_id GROUP BY p.category_id,p.product_id), ranked AS (SELECT category_id,product_id,revenue,RANK() OVER(PARTITION BY category_id ORDER BY revenue DESC) AS revenue_rank FROM revenues) SELECT category_id,product_id,revenue,revenue_rank FROM ranked WHERE revenue_rank<=3 ORDER BY category_id,revenue_rank,product_id",
            "SELECT order_id,customer_id,order_date,total FROM orders WHERE status='paid' AND order_date<@end AND order_id NOT IN(SELECT order_id FROM shipments) ORDER BY order_date,order_id",
        ];
        // The archive refused the shipments child during its first materialization.
        foreach (string sql in remaining)
        {
            if (sql.StartsWith("WITH", StringComparison.Ordinal))
            {
                await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, guard.Token))
                {
                    long count = 0;
                    await foreach (var row in result.GetRowsAsync(guard.Token))
                    {
                        long category = count / 1250;
                        row.GetInt64(0).ShouldBe(category); row.GetInt64(1).ShouldBe(category + count % 1250 * 400);
                        row.GetValue(2).ShouldBe(1m); row.GetInt64(3).ShouldBe(1); count++;
                    }
                    count.ShouldBe(500000);
                    SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().Batches.ShouldBeGreaterThan(0);
                    _output.WriteLine($"COMMERCE_WINDOW|rows={count}|runs={SqlHashSpillMetrics.For(session.LastStatementMetrics!)!.Runs}|examined={session.LastStatementMetrics!.RecordsExamined}");
                }
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0); session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
                TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
                continue;
            }
            await using (var result = (DatabaseResultSet)await session.ExecuteAsync(sql, parameters, guard.Token))
            {
                long expected = 800000;
                await foreach (var row in result.GetRowsAsync(guard.Token))
                {
                    row.GetInt64(0).ShouldBe(expected);
                    row.GetInt64(1).ShouldBe(expected % 250000);
                    row.GetValue(2).ShouldBe(new DateTime(2025, 6, 1));
                    row.GetValue(3).ShouldBe(10m);
                    expected++;
                }
                expected.ShouldBe(1500000);
            }
            var metrics = session.LastStatementMetrics!;
            metrics.RecordsExamined.ShouldBe(2300000);
            metrics.HashMemoryBytes.ShouldBe(0); metrics.PlainSelectMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);

            // Each new temp statement reads the engine quota, so the same orders
            // and shipments also exercise the archive's zero-quota refusal.
            long? previousQuota = engine.EngineOptions.StatementTempSpaceQuota;
            try
            {
                engine.EngineOptions.StatementTempSpaceQuota = 0;
                var failure = await Should.ThrowAsync<DatabaseException>(() => session.ExecuteAsync(sql, parameters, guard.Token).AsTask());
                var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
                diagnostic.Code.ShouldBe("CS05067");
                diagnostic.Message.ShouldBe("The statement memory budget of 67108864 bytes was exceeded.");
                session.LastStatementMetrics!.RecordsExamined.ShouldBe(699051);
                TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
            }
            finally { engine.EngineOptions.StatementTempSpaceQuota = previousQuota; }
        }
    }
    [Fact(DisplayName = "Cohesion Test [Sql] - Unordered repeat customers proxy uses one ordinal sort and an output spool (#1789)")]
    public async Task ExecuteAsync_UnorderedRepeatCustomers_ShouldPreserveOrdinalOutput()
    {
        // Arrange
        using var guard=new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var builder=SqlDatabaseEngine.CreateBuilder("unordered-commerce");
        builder.Options.TempDirectory=System.IO.Path.Combine(_root,".repeat");
        builder.Options.StatementMemoryBudget=8388608; builder.Options.StatementTempSpaceQuota=268435456;
        await using var engine=await builder.BuildAsync(guard.Token);
        await using var session=await (await engine.CreateDatabaseAsync("db",guard.Token)).CreateSessionAsync(guard.Token);
        await session.ExecuteAsync("CREATE TABLE orders(order_id BIGINT,customer_id BIGINT,order_date TIMESTAMP,total NUMERIC(12,2))",cancellationToken:guard.Token);
        for(int first=0;first<1500000;first+=2000)
        {
            await session.ExecuteAsync("INSERT INTO orders VALUES"+string.Join(',',Enumerable.Range(first,2000).Select(i=>$"({i},{i%250000},TIMESTAMP '2025-06-01',10.00)")),cancellationToken:guard.Token);
        }
        // Act
        var watch=Stopwatch.StartNew();
        await using var result=(DatabaseResultSet)await session.ExecuteAsync("SELECT customer_id,COUNT(*) AS order_count,SUM(total) AS revenue FROM orders WHERE order_date>=TIMESTAMP '2025-01-01' AND order_date<TIMESTAMP '2026-01-01' GROUP BY customer_id HAVING COUNT(*)>=5",cancellationToken:guard.Token);
        long count=0;
        // Assert
        await foreach(var row in result.GetRowsAsync(guard.Token))
        { row.GetInt64(0).ShouldBe(count++); row.GetInt64(1).ShouldBe(6); row.GetValue(2).ShouldBe(60m); }
        count.ShouldBe(250000);
        var h=SqlHashSpillMetrics.For(session.LastStatementMetrics!)!;var sort=SqlSortSpillMetrics.For(session.LastStatementMetrics!);
        _output.WriteLine($"HASH_REPEAT_UNORDERED|rows={count}|hash_bytes={h.PhysicalBytes}|hash_peak={h.PeakBytes}|sort_bytes={sort?.PhysicalBytes}|sort_peak={sort?.PeakBytes}|ms={watch.Elapsed.TotalMilliseconds:F3}");
    }
}
