using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlByteSortMemoryTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - A single wide projection can fit below the initial slot and scratch charge")]
    public async Task Add_FirstRow_ShouldKeepTheValueCollectorsExactGrant()
    {
        // Arrange
        const int grant = 520;
        await using var query = new SqlByteSortCase(false, 1 << 20);
        await query.SeedAsync(1);
        var key = SqlByteSortCase.Key(DatabaseType.Int32);
        object?[] output = [1, new string('x', 131)];
        foreach (bool force in new[] { true, false })
        {
            query.Catalog.ForceValueSortForTest = force;
            var metrics = new SqlStatementMetrics();
            using var collector = new SqlRowCollector([key], null, null, null, default, metrics, grant, catalog: query.Catalog);
            var keys = collector.Keys();
            keys[0] = output[0];

            // Act
            collector.Add(output, keys, query.Session);
            var rows = collector.Finish();

            // Assert
            rows.Single().ShouldBeSameAs(output);
            metrics.PeakHashMemoryBytes.ShouldBe(grant);
            metrics.HashMemoryBytes.ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A list sort can return shared source keys to the value ledger")]
    public async Task ExecuteAsync_SharedSource_ShouldKeepFittingAfterRefusal()
    {
        // Arrange
        var calls = new List<int>();
        await using var query = new SqlByteSortCase(false, 196608, calls);
        await query.SeedAsync(1);
        await query.Session.ExecuteAsync("CREATE TABLE nums(id INT)");
        await query.Session.ExecuteAsync("INSERT INTO nums SELECT i FROM generate_series(1,240) s(i)");
        await query.Session.ExecuteAsync("CREATE TABLE b(w TEXT)");
        await query.Session.ExecuteAsync("INSERT INTO b VALUES(RPAD('z',1024,'z'))");
        const string sql = "SELECT stamp(nums.id) FROM b CROSS JOIN nums ORDER BY b.w,nums.id DESC";
        var expected = await query.RunAsync(sql, force: true);
        calls.Clear();

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        expected.Code.ShouldBeNull();
        actual.Matches(expected, sql);
        query.Paths.ShouldContain("list");
        calls.ShouldBe(Enumerable.Range(1, 240).Reverse());
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A fitting value sort stays admitted when long projected suffixes fill the grant")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_GrantSweep_ShouldKeepFittingQueries(bool files)
    {
        // Arrange
        int fits = 0, refusals = 0;
        foreach (int budget in new[] { 65536, 98304, 131072, 163840, 196608, 262144, 393216, 524288, 1048576 })
        {
            await using var query = new SqlByteSortCase(files, budget);
            await query.SeedAsync(470);
            foreach (string sql in new[]
            {
                "SELECT id FROM t ORDER BY k,id DESC",
                "SELECT id,RPAD('Á',260,'É') || CAST(k AS TEXT) AS w FROM t ORDER BY w,id",
                "SELECT id,RPAD('Á',260,'É') || CAST(k AS TEXT) AS w FROM t ORDER BY w DESC LIMIT 120 OFFSET 40",
                "SELECT v FROM t ORDER BY v",
            })
            {
                // Act
                var expected = await query.RunAsync(sql, force: true);
                var actual = await query.RunAsync(sql);

                // Assert
                if (expected.Code is null) { actual.Matches(expected, sql + " at " + budget); fits++; }
                else { refusals++; }
                query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
            }
        }
        fits.ShouldBeGreaterThan(0);
        if (!files) { refusals.ShouldBeGreaterThan(0); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A shared wide key outside the output stays admitted wherever the value sort is")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_SharedHiddenKey_ShouldKeepFittingQueries(bool files)
    {
        // Arrange
        int fits = 0, refusals = 0;
        for (int budget = 32768; budget <= 229376; budget += 16384)
        {
            await using var query = new SqlByteSortCase(files, budget, calls: []);
            await query.SeedAsync(60);
            await query.Session.ExecuteAsync("CREATE TABLE b(w TEXT)");
            foreach (string text in new[] { "RPAD('z',9000,'z')", "RPAD('y',9000,'y')", "'x'" })
            {
                await query.Session.ExecuteAsync($"INSERT INTO b VALUES({text})");
            }
            foreach (string sql in new[]
            {
                "SELECT t.id FROM b CROSS JOIN t ORDER BY COALESCE(b.w,b.w) DESC,t.id LIMIT 40",
                "SELECT t.id FROM b CROSS JOIN t ORDER BY COALESCE(b.w,b.w),t.id DESC",
                // A volatile call in the list keeps the sort in front of it.
                "SELECT stamp(t.id) FROM b CROSS JOIN t ORDER BY b.w DESC,t.id",
                "SELECT stamp(t.id) FROM b CROSS JOIN t ORDER BY COALESCE(b.w,b.w),t.id DESC",
            })
            {
                // Act
                var expected = await query.RunAsync(sql, force: true);
                var actual = await query.RunAsync(sql);

                // Assert
                if (expected.Code is null) { actual.Matches(expected, sql + " at " + budget); fits++; }
                else { refusals++; }
                query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
            }
        }
        fits.ShouldBeGreaterThan(0);
        refusals.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Rows that a sort leaves in memory make room for their output")]
    [InlineData("stamp(id)")]
    [InlineData("stamp(id),RPAD('o',300,'o') || CAST(id AS TEXT)")]
    public async Task ExecuteAsync_VolatileListOverSortedRows_ShouldAnswerAtEveryLimitAboveTheFirst(string list)
    {
        // Arrange
        string sql = $"SELECT {list} FROM w ORDER BY k,id";
        SqlByteSortCase.Result? first = null;
        for (int budget = 163840; budget <= 425984; budget += 8192)
        {
            List<int> calls = [];
            await using var query = new SqlByteSortCase(true, budget, calls);
            await query.SeedAsync(0);
            await query.Session.ExecuteAsync("CREATE TABLE w(id INT,k INT)");
            for (int start = 1; start < 1800; start += 450)
            {
                await query.Session.ExecuteAsync($"INSERT INTO w SELECT i,(i*37)%900 FROM generate_series({start},{start + 449}) g(i)");
            }

            // Act
            var actual = await query.RunAsync(sql);

            // Assert
            query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
            first ??= actual.Code is null ? actual : null;
            if (first is null) { continue; }
            actual.Matches(first, sql + " at " + budget);
            calls.ShouldBe(first.Rows.Select(row => (int)row[0]!), "Each row is projected once, in its order, at " + budget);
        }

        first.ShouldNotBeNull();
        first.Rows.Count.ShouldBe(1800);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A list that was sorted in place gives up each row that is projected")]
    public async Task ExecuteAsync_VolatileListOverSortedRows_ShouldNotHoldRowsBesideTheirOutput()
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 20, calls: []);
        await query.SeedAsync(0);
        await query.Session.ExecuteAsync("CREATE TABLE w(id INT,k INT)");
        await query.Session.ExecuteAsync("INSERT INTO w SELECT i,(i*37)%900 FROM generate_series(1,1800) g(i)");

        // Act
        var actual = await query.RunAsync("SELECT stamp(id) FROM w ORDER BY k,id");

        // Assert. The rows hold 244,800 bytes, their sort 92,864 more. The output takes 172,800.
        actual.Rows.Count.ShouldBe(1800);
        query.Metrics.PeakHashMemoryBytes.ShouldBe(337664);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A volatile key keeps its only value when a sort returns to values")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_VolatileKeyBesideSharedText_ShouldEvaluateItOncePerRow(bool files)
    {
        // Arrange
        int fits = 0;
        for (int budget = 163840; budget <= 229376; budget += 8192)
        {
            List<int> calls = [];
            await using var query = new SqlByteSortCase(files, budget, calls);
            await query.SeedAsync(60);
            await query.Session.ExecuteAsync("CREATE TABLE b(w TEXT)");
            foreach (string text in new[] { "RPAD('z',9000,'z')", "RPAD('y',9000,'y')", "'x'" })
            {
                await query.Session.ExecuteAsync($"INSERT INTO b VALUES({text})");
            }

            // Act
            var actual = await query.RunAsync("SELECT stamp(t.id) FROM b CROSS JOIN t ORDER BY b.w DESC,stamp(t.id) % 7,t.id");

            // Assert. The key and the list call the function once for each row.
            if (actual.Code is not null) { continue; }
            fits++;
            actual.Rows.Count.ShouldBe(180);
            calls.Count.ShouldBe(360, "at " + budget);
        }

        fits.ShouldBeGreaterThan(4);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The merge of wide rows leaves room for the keys that DISTINCT ON keeps")]
    public async Task ExecuteAsync_DistinctOnWideRows_ShouldAnswerAtEveryLimitAboveTheFirst()
    {
        // Arrange
        SqlByteSortCase.Result? first = null;
        for (int budget = 196608; budget <= 458752; budget += 16384)
        {
            await using var query = new SqlByteSortCase(true, budget);
            await query.SeedAsync(0);
            await query.Session.ExecuteAsync("CREATE TABLE d(id INT,v TEXT)");
            await query.Session.ExecuteAsync("INSERT INTO d SELECT i,CAST(i%40 AS TEXT) || RPAD('w',9000,'w') FROM generate_series(1,80) g(i)");
            const string sql = "SELECT DISTINCT ON (v) v,id FROM d ORDER BY v DESC,id";

            // Act
            var expected = await query.RunAsync(sql, force: true);
            var actual = await query.RunAsync(sql);

            // Assert
            first ??= actual.Code is null ? actual : null;
            if (first is not null) { actual.Matches(first, sql + " at " + budget); }
            if (expected.Code is null) { actual.Matches(expected, "value sort at " + budget); }
            query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
        }
        first.ShouldNotBeNull();
        first.Rows.Count.ShouldBe(40);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SELECT DISTINCT over sorted rows answers at every limit above the first")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_SortedDistinct_ShouldUseFilesWhenTheSetDoesNotFit(bool force)
    {
        // Arrange
        SqlByteSortCase.Result? first = null;
        for (int budget = 163840; budget <= 491520; budget += 16384)
        {
            await using var query = new SqlByteSortCase(true, budget);
            await query.SeedAsync(1000);
            const string sql = "SELECT DISTINCT k,n,v FROM t ORDER BY k,n LIMIT 300 OFFSET 20";

            // Act
            var actual = await query.RunAsync(sql, force);

            // Assert
            first ??= actual.Code is null ? actual : null;
            if (first is not null) { actual.Matches(first, sql + " at " + budget); }
            query.Metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(budget);
        }
        first.ShouldNotBeNull();
        first.Rows.Count.ShouldBe(300);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A long shared join value charges one identity through heap replacement")]
    public async Task ExecuteAsync_SharedOutput_ShouldKeepOneWideValue()
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 196608);
        await query.SeedAsync(320);
        await query.Session.ExecuteAsync("CREATE TABLE b(w TEXT)");
        await query.Session.ExecuteAsync("INSERT INTO b VALUES(RPAD('z',1024,'z'))");
        const string sql = "SELECT b.w,t.id FROM b CROSS JOIN t ORDER BY b.w,t.id DESC LIMIT 250";

        // Act
        var expected = await query.RunAsync(sql, force: true);
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Matches(expected, sql);
        actual.Rows.Count.ShouldBe(250);
        actual.Rows.Select(row => row[1]).ShouldBe(Enumerable.Range(70, 250).Reverse().Cast<object>());
        query.Metrics.PeakOrderedRows.ShouldBe(250);
        // The sort reads the shared text from its rows and never copies it for each of them.
        query.Metrics.PeakHashMemoryBytes.ShouldBeLessThan(98304);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A refused row first takes the memory of the kept text objects")]
    public async Task Add_RefusedRow_ShouldReleaseTheKeptObjectsFirst()
    {
        // Arrange. Two long texts come in turn, so the sort keeps their objects to find them again.
        const int grant = 1 << 20, letters = 4000, count = 40;
        await using var query = new SqlByteSortCase(false, grant);
        await query.SeedAsync(1);
        var metrics = new SqlStatementMetrics();
        using var collector = new SqlRowCollector([SqlByteSortCase.Key(DatabaseType.String, slot: -1)], null, null,
            null, default, metrics, grant, catalog: query.Catalog);
        string[] texts = [new('b', letters), new('a', letters)];
        var keys = collector.Keys();
        for (int i = 0; i < count; i++) { Add(i); }
        long held = grant - metrics.HashMemoryBytes;
        metrics.ReserveHashMemory(held, grant);

        // Act
        Add(count);

        // Assert. A sort that compares bytes fills the same vector for each row.
        collector.Keys().ShouldBeSameAs(keys);
        metrics.HashMemoryBytes.ShouldBeLessThan(grant - 2 * letters);
        metrics.ReleaseHashMemory(held);
        collector.Finish().Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(0, count + 1).OrderBy(i => texts[i % 2]));
        metrics.HashMemoryBytes.ShouldBe(0);

        void Add(int i)
        {
            keys[0] = texts[i % 2];
            collector.Add([i], keys, query.Session);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A bounded sort gives back the memory of each wider row that leaves")]
    public async Task Add_NarrowerReplacement_ShouldReleaseTheDifference()
    {
        // Arrange. With an odd bound every row replaces one of the other width.
        const int grant = 32768, bound = 7, count = 4000;
        await using var query = new SqlByteSortCase(false, grant);
        await query.SeedAsync(1);
        var metrics = new SqlStatementMetrics();
        using var collector = new SqlRowCollector([SqlByteSortCase.Key(DatabaseType.Int32, slot: -1)], null,
            new SqlRowCount(null, "LIMIT", null, bound), null, default, metrics, grant, catalog: query.Catalog);
        string[] texts = [new('x', 10), new('y', 200)];

        // Act
        for (int i = 0; i < count; i++)
        {
            var keys = collector.Keys();
            keys[0] = -i;
            collector.Add([i, texts[i % 2]], keys, query.Session);
            metrics.HashMemoryBytes.ShouldBeLessThan(8192);
        }
        var rows = collector.Finish();

        // Assert
        rows.Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(count - bound, bound).Reverse());
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - The collector reserves output arrays, slots and overlapping sort blocks")]
    public async Task Add_MultipleBlocks_ShouldCoverArrayStorage()
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 24);
        await query.SeedAsync(1);
        var metrics = new SqlStatementMetrics();
        using var collector = new SqlRowCollector([SqlByteSortCase.Key(DatabaseType.Int32)], null, null,
            null, default, metrics, 1 << 24, catalog: query.Catalog);
        const int count = 8192;

        // Act
        for (int i = 0; i < count; i++)
        {
            var keys = collector.Keys();
            keys[0] = count - i;
            collector.Add([keys[0]], keys);
        }
        var rows = collector.Finish();

        // Assert
        rows.Count.ShouldBe(count);
        metrics.PeakHashMemoryBytes.ShouldBeGreaterThanOrEqualTo((32 + 24 + 8 + 24 + 24) * count + 3 * 24);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Actual block and suffix allocations follow their reservations")]
    [InlineData(false)]
    [InlineData(true)]
    public void Add_GrowingArrays_ShouldReserveBeforeAllocating(bool suffix)
    {
        // Arrange
        long start = 0, requested = 0, live = 0, peak = 0;
        bool early = false;
        var key = SqlByteSortCase.Key(suffix ? DatabaseType.String : DatabaseType.Int32);
        var order = new SqlByteOrder([key], bytes =>
        {
            if (start != 0 && GC.GetAllocatedBytesForCurrentThread() - start > requested) { early = true; }
            requested += bytes;
            live += bytes;
            peak = Math.Max(peak, live);
        }, bytes => live -= bytes, default);
        order.Keys[0] = suffix ? new string('a', 65) : 1;
        order.Encode(order.Keys).ShouldBeTrue();
        long workspace = live;
        requested = 0;
        const int count = 10307;

        // Act
        start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++) { order.Add(); }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        order.ReleaseRecords();

        // Assert
        early.ShouldBeFalse();
        requested.ShouldBe(allocated);
        peak.ShouldBeGreaterThanOrEqualTo(workspace + count * (24L + (suffix ? 55 : 0)));
        live.ShouldBe(workspace);
    }
}
