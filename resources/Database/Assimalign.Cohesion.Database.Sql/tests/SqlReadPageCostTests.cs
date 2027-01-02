using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Internal;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlReadPageCostTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - A fitting owner has no misses and both estimates agree at the cache boundary")]
    public void PageMisses_GrowingVisitCount_ShouldCrossFromFillingToEviction()
    {
        // A 100-page share of a 300-page owner fills at 120 visits.
        SqlPlanExecutor.PageMisses(300, 400, 600).ShouldBe(0d);
        SqlPlanExecutor.PageMisses(300, 300, 600).ShouldBe(0d);
        SqlPlanExecutor.PageMisses(300, 100, 0).ShouldBe(0d);
        SqlPlanExecutor.PageMisses(300, 100, 60).ShouldBe(600d / 11, 1e-9);
        SqlPlanExecutor.PageMisses(300, 100, 120).ShouldBe(100d, 1e-9);
        SqlPlanExecutor.PageMisses(300, 100, 121).ShouldBe(100 + 2d / 3, 1e-9);
        SqlPlanExecutor.PageMisses(300, 100, 300).ShouldBe(220d, 1e-9);

        // One and ten percent of two million scattered rows. Visits from
        // all the outer keys of a loop share the same cache.
        SqlPlanExecutor.PageMisses(33_664, 4_096, 20_000).ShouldBe(17_831.867859, 1e-6);
        SqlPlanExecutor.PageMisses(33_664, 4_096, 200_000).ShouldBe(175_930.727175, 1e-6);

        var index = new SqlLinearJoinIndex([1], [1], Covered: true)
        { Read = new SqlLoopRead(2000, 300, 100, 0.15) };
        // The first 300 probes pay for 220 misses between them.
        index.ProbeCost(1, 300, 2000).ShouldBe(300 * (SqlLinearJoinSearch.SeekCost +
            SqlLinearJoinSearch.ScanCost) + 220 * SqlPlanExecutor.FetchMiss, 1e-9);
        // A ten-row page is still consecutive. Its ten probes share a descent.
        var walk = index with { InStep = true, Read = new SqlLoopRead(2000, 300, 300, 0.15) };
        walk.ProbeCost(1, 10, 2000).ShouldBe(SqlLinearJoinSearch.SeekCost + 10 * SqlLinearJoinSearch.ScanCost);
        walk.ProbeCost(1, 10, 10).ShouldBe(10 * (SqlLinearJoinSearch.SeekCost + SqlLinearJoinSearch.ScanCost));
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Range choices distinguish adjacent records, scattered fetches and clustered keys")]
    public async Task ExecuteAsync_FileRanges_ShouldPriceLocalityAndCacheCapacity()
    {
        // Arrange. Insertion order agrees with id. The coprime multiplier
        // scatters consecutive k values across the same set of rows.
        const int count = 40_000;
        var root = Directory.CreateTempSubdirectory("read-pages-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("ranges", new() { RootPath = root.FullName });
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await Execute(session, "CREATE TABLE h(id INT NOT NULL,k INT NOT NULL,v INT NOT NULL,pad TEXT)");
            await Execute(session, $"INSERT INTO h SELECT n,MOD(n*7919,{count}),n+1,RPAD('x',80,'x') " +
                $"FROM GENERATE_SERIES(0,{count - 1}) g(n)");
            await Execute(session, "CREATE UNIQUE INDEX hi ON h(id)");
            await Execute(session, "CREATE INDEX hk ON h(k)");
            await Execute(session, "CREATE TABLE c AS SELECT id,k,v FROM h");
            await Execute(session, "CREATE UNIQUE CLUSTERED INDEX ci ON c(id)");
            await Execute(session, "CREATE INDEX ck ON c(k)");

            database.Catalog.TryGetTable("dbo", "h", out var heap).ShouldBeTrue();
            database.Catalog.TryGetTable("dbo", "c", out var clustered).ShouldBeTrue();
            var storage = database.DataStorage;
            int records = storage.GetOwnerPageCount(heap.ObjectId);
            storage.GetOwnerPageCount(clustered.ObjectId).ShouldBe(0);
            database.IndexManager.TryGetIndex(clustered.ObjectId, "ci", out var tree).ShouldBeTrue();
            int main = database.IndexManager.PageCount(clustered.ClusteredIndex!, tree);
            records.ShouldBeGreaterThan(256);
            main.ShouldBeGreaterThan(0);

            // Act and assert. Resize only between statements so the owner
            // and its row counts are identical on both sides of the comparison.
            foreach (bool fits in new[] { false, true })
            {
                storage.BufferPoolCapacity = fits ? records * 2 : records / 2;
                foreach (int rows in new[] { count / 1000, count / 100, count / 10, count / 2 })
                {
                    bool adjacent = rows < count / 2 || !fits;
                    bool scattered = rows <= count / 100 || fits && rows == count / 10;
                    await Check("h", "id", rows, adjacent ? "IndexSeek" : "TableScan", adjacent ? "hi" : null, fits);
                    await Check("h", "k", rows, scattered ? "IndexSeek" : "TableScan", scattered ? "hk" : null, fits);
                }
                storage.BufferPoolCapacity = fits ? main * 2 : main / 2;
                foreach (int rows in new[] { count / 1000, count / 100, count / 10, count / 2 })
                {
                    await Check("c", "id", rows, "ClusteredIndexSeek", "ci", fits);
                    bool scattered = rows <= count / 100 || fits && rows == count / 10;
                    await Check("c", "k", rows, scattered ? "IndexSeek" : "ClusteredIndexScan",
                        scattered ? "ck" : "ci", fits);
                }
            }

            async Task Check(string table, string key, int rows, string method, string? index, bool fits)
            {
                string sql = $"SELECT v FROM {table} WHERE {key}<{rows}";
                var plan = await Rows(session, "EXPLAIN ANALYZE " + sql);
                var reads = plan.Where(row => row[2] is "TableScan" or "IndexSeek" or
                    "ClusteredIndexScan" or "ClusteredIndexSeek").ToArray();
                reads.Length.ShouldBe(1, sql + " " + string.Join(",", plan.Select(row => row[2])));
                var read = reads[0];
                string context = $"{sql}, cache={storage.BufferPoolCapacity}, read={read[2]}, detail={read[5]}";
                read[2].ShouldBe(method, context);
                read[4].ShouldBe(index, context);
                long examined = method is "TableScan" or "ClusteredIndexScan" ? count : rows;
                read[7].ShouldBeOfType<long>().ShouldBe(examined, context);
                session.LastStatementMetrics!.RecordsExamined.ShouldBe(examined, context);
                var values = await Rows(session, sql);
                var expected = Enumerable.Range(0, count)
                    .Where(n => (key == "id" ? n : n * 7919 % count) < rows).Select(n => n + 1);
                values.Select(row => row[0].ShouldBeOfType<int>()).Order().ShouldBe(expected, context);
                if (rows < 1000 || method == "ClusteredIndexSeek") { return; }
                var fields = read[5].ShouldBeOfType<string>().Split(';', StringSplitOptions.TrimEntries);
                fields.Count(part => part.StartsWith("pages=", StringComparison.Ordinal)).ShouldBe(1, context);
                var field = fields.Single(part => part.StartsWith("pages=", StringComparison.Ordinal));
                double misses = double.Parse(field["pages=".Length..], CultureInfo.InvariantCulture);
                if (fits) { misses.ShouldBe(0d, context); }
                else if (method == "TableScan") { misses.ShouldBe((double)records, context); }
                else { misses.ShouldBeGreaterThan(0d, context); }
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The inputs of a join share the page cache, and a small one leaves its rest to the others")]
    public async Task ExecuteAsync_JoinedRanges_ShouldShareTheCache()
    {
        // Arrange. The coprime multiplier scatters consecutive k values across all rows.
        const int count = 20_000;
        const string single = "SELECT v FROM x WHERE k<3000";
        const string joined = "SELECT COUNT(*) FROM x JOIN y ON y.v=x.v JOIN z ON z.v=x.v WHERE x.k<3000 AND y.k<3000";
        var root = Directory.CreateTempSubdirectory("shared-pages-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("shares", new() { RootPath = root.FullName });
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            foreach (string table in new[] { "x", "y" })
            {
                await Execute(session, $"CREATE TABLE {table}(v INT NOT NULL,k INT NOT NULL,pad TEXT)");
                await Execute(session, $"INSERT INTO {table} SELECT n,MOD(n*7919,{count}),RPAD('x',80,'x') FROM GENERATE_SERIES(0,{count - 1}) g(n)");
                await Execute(session, $"CREATE INDEX {table}k ON {table}(k)");
            }
            await Execute(session, "CREATE TABLE z(v INT NOT NULL)");
            await Execute(session, "INSERT INTO z SELECT n FROM GENERATE_SERIES(0,999) g(n)");
            var storage = database.DataStorage;
            int large = Pages("x"), small = Pages("z");
            Pages("y").ShouldBe(large);
            int matches = Enumerable.Range(0, 1000).Count(n => n * 7919 % count < 3000);

            // Act and assert. One table and the small one fit into the first cache, all three into the second.
            foreach (var (capacity, method) in new[] { (large + small, "TableScan"), (2 * large + small, "IndexSeek") })
            {
                storage.BufferPoolCapacity = capacity;
                (await Methods(single)).ShouldBe(["IndexSeek"], $"{single}, cache={capacity}");
                var methods = await Methods(joined);
                methods.Count(item => item == method).ShouldBe(method == "IndexSeek" ? 2 : 3,
                    $"{joined}, cache={capacity}, reads={string.Join(",", methods)}");
                (await Rows(session, joined)).Single()[0].ShouldBe((long)matches);
            }

            int Pages(string name)
            {
                database.Catalog.TryGetTable("dbo", name, out var table).ShouldBeTrue();
                return storage.GetOwnerPageCount(table.ObjectId);
            }

            async Task<string[]> Methods(string sql) => (await Rows(session, "EXPLAIN " + sql))
                .Select(row => row[2].ShouldBeOfType<string>()).Where(item => item is "TableScan" or "IndexSeek").ToArray();
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cached join checks page growth even when the count probe stays unchanged")]
    public async Task ExecuteAsync_WiderRows_ShouldRepriceTheCachedJoin()
    {
        // Arrange. Keep both indexed inputs larger than the count probe.
        await using var engine = SqlDatabaseEngine.Create("page-growth", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY,k INT,v TEXT)");
        await Execute(session, "CREATE TABLE b(id INT PRIMARY KEY,k INT)");
        await Execute(session, "INSERT INTO a SELECT n,n,'x' FROM GENERATE_SERIES(1,4096) g(n)");
        await Execute(session, "INSERT INTO b SELECT n,n FROM GENERATE_SERIES(1,4096) g(n)");
        database.Catalog.TryGetTable("dbo", "a", out var table).ShouldBeTrue();
        int before = database.DataStorage.GetOwnerPageCount(table.ObjectId);
        const string sql = "SELECT a.v,b.id FROM a JOIN b ON a.k=b.k";
        var hits = new List<bool>();
        var searches = new List<SqlSearchedJoinPlan>();
        database.PlanCache.Planned = (plan, hit) =>
        {
            if (plan is SqlSearchedJoinPlan join)
            {
                hits.Add(hit);
                if (!hit) { searches.Add(join); }
            }
        };
        try
        {
            // Act. The new keys sort after the complete probed prefix.
            (await Rows(session, sql)).Length.ShouldBe(4096);
            (await Rows(session, sql)).Length.ShouldBe(4096);
            await Execute(session, "INSERT INTO a SELECT n,n,RPAD('x',900,'x') FROM GENERATE_SERIES(4097,4608) g(n)");
            (await Rows(session, sql)).Length.ShouldBe(4096);
            (await Rows(session, sql)).Length.ShouldBe(4096);

            // Assert. Only page growth reaches the factor-of-two threshold.
            database.DataStorage.GetOwnerPageCount(table.ObjectId).ShouldBeGreaterThan(2 * before);
            hits.ShouldBe([false, true, false, true]);
            searches.Count.ShouldBe(2);
            searches[0].InputEstimates![0].ShouldBe(searches[1].InputEstimates![0]);
            searches[1].InputSizes![0].ShouldBeLessThan(2 * searches[0].InputSizes![0]);
        }
        finally { database.PlanCache.Planned = null; }
    }
}
