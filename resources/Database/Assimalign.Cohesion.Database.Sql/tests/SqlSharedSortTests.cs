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

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlSharedSortTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Shared keys fit the join grant even with no room for a file")]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(2000000L)]
    public async Task ExecuteAsync_SharedJoin_ShouldReturnEveryRowAdmittedByValues(long? quota)
    {
        // Arrange
        (string Sql, int Minimum)[] cases =
        [
            ("SELECT t.id FROM b CROSS JOIN t ORDER BY b.w DESC,t.id", 98304),
            ("SELECT t.id,b.w FROM b CROSS JOIN t ORDER BY b.w DESC,t.id", 98304),
            ("SELECT stamp(t.id) FROM b CROSS JOIN t ORDER BY b.w DESC,t.id", 196608),
            ("SELECT t.id,row_number() OVER (PARTITION BY b.w ORDER BY t.id) FROM b CROSS JOIN t", 131072),
        ];
        var answers = new List<SqlByteSortCase.Result>();
        await using var reference = new SqlByteSortCase(false, 1 << 24, []);
        await SqlSharedKeyCases.SeedJoinAsync(reference);
        reference.Catalog.ForceRowWindowsForTest = true;
        foreach (var (sql, _) in cases)
        {
            var result = await reference.RunAsync(sql, force: true);
            result.Rows.Count.ShouldBe(180);
            answers.Add(result);
        }
        for (int grant = 98304; grant <= 294912; grant += 32768)
        {
            List<int> calls = [];
            await using var query = new SqlByteSortCase(true, grant, calls, quota);
            await SqlSharedKeyCases.SeedJoinAsync(query);
            for (int i = 0; i < cases.Length; i++)
            {
                // Act
                var (sql, minimum) = cases[i];
                var actual = await query.RunAsync(sql);

                // Assert
                query.Metrics.HashMemoryBytes.ShouldBe(0);
                if (grant < minimum && actual.Code is not null)
                {
                    actual.Code.ShouldBe(i == 2 ? "CS05067" : "CS05079");
                    continue;
                }
                actual.Matches(answers[i], sql + " at " + grant);
                actual.Written.ShouldBe(0);
                if (i == 2) { calls.ShouldBe(answers[i].Rows.Select(row => (int)row[0]!)); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - The sort and the window keep ten shared texts for a thousand rows")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_TenSharedValues_ShouldStayWithinHalfAMegabyte(bool window)
    {
        // Arrange
        await using var query = new SqlByteSortCase(false, 1 << 26);
        await query.StartAsync();
        await query.Session.ExecuteAsync("CREATE TABLE o(id INT,c INT)");
        await query.Session.ExecuteAsync("INSERT INTO o SELECT i,1+i%10 FROM generate_series(1,1000) g(i)");
        await query.Session.ExecuteAsync("CREATE TABLE c(id INT,d TEXT)");
        await query.Session.ExecuteAsync("INSERT INTO c SELECT i,CAST(i AS TEXT)||RPAD('é',2000,'é') FROM generate_series(1,10) g(i)");
        string sql = window
            ? "SELECT o.id,row_number() OVER(PARTITION BY c.d ORDER BY o.id) FROM c JOIN o ON o.c=c.id"
            : "SELECT o.id FROM c JOIN o ON o.c=c.id ORDER BY c.d,o.id";
        query.Catalog.ForceRowWindowsForTest = true;
        var expected = await query.RunAsync(sql, force: true);
        query.Catalog.ForceRowWindowsForTest = false;
        var phases = new List<string>();
        query.Catalog.ObserveWindowForTest = phases.Add;

        // Act
        var actual = await query.RunAsync(sql);

        // Assert
        actual.Rows.Count.ShouldBe(1000);
        actual.Matches(expected, sql);
        if (window) { phases.ShouldContain("positions"); }
        else { query.Paths.ShouldContain("bytes"); }
        query.Metrics.PeakHashMemoryBytes.ShouldBeLessThan(524288);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A prefix too large to merge recovers one value per segment")]
    [InlineData(false, 0L)]
    [InlineData(true, 0L)]
    [InlineData(true, 786432L)]
    [InlineData(true, 2000000L)]
    public async Task Add_ExpandedPrefixOverQuota_ShouldResumeSharedValues(bool files, long quota)
    {
        // Arrange
        const int grant = 196608;
        await using var query = new SqlByteSortCase(files, grant, quota: quota);
        await query.StartAsync();
        var metrics = new SqlStatementMetrics();
        var key = SqlByteSortCase.Key(DatabaseType.String, slot: -1);
        using var collector = new SqlRowCollector([key], null, null, null, default, metrics, grant, catalog: query.Catalog);
        string[] texts = [new('z', 9000), new('a', 9000)];
        bool refused = false;
        SqlStatementMetrics.AfterMemoryReservation = (owner, bytes) =>
        {
            // The 129th row needs a block. Its prefix alone exceeds a megabyte on disk.
            if (owner != metrics || bytes != 24 + 128 * 24) { return; }
            refused = true;
            throw SqlExecutionException.StatementMemoryBudget(grant);
        };

        // Act
        try
        {
            for (int i = 0; i < 180; i++)
            {
                var keys = collector.Keys();
                keys[0] = texts[i % 2];
                collector.Add([i], keys, query.Session);
            }
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        refused.ShouldBeTrue();
        collector.HasSpilled.ShouldBeFalse();
        collector.Finish().Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(0, 180).OrderByDescending(i => i % 2));
        metrics.PeakHashMemoryBytes.ShouldBeLessThan(131072);
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Shared and independent keys write equal files in the same stable order")]
    public async Task TakeSpilled_SharedText_ShouldFlattenThePrefixAndPendingKey()
    {
        // Arrange
        const int grant = 196608;
        await using var query = new SqlByteSortCase(true, grant);
        await query.StartAsync();
        string common = new string('A', 160) + "\0";
        string[] texts = [common + "z", common + "b", common + "Z", common];
        var column = SqlByteSortCase.Key(DatabaseType.String, true, collation: Collation.CaseInsensitive, slot: -1);
        long? written = null;
        var expected = new List<int>();
        for (int pass = 0; pass < 3; pass++)
        {
            var metrics = new SqlStatementMetrics();
            using var collector = new SqlRowCollector([column], null, null, null, default, metrics, grant, catalog: query.Catalog);
            var actual = new List<int>();

            // Act
            for (int i = 0; i < 420; i++)
            {
                var keys = collector.Keys();
                string text = texts[i % texts.Length];
                keys[0] = pass == 2 ? new string(text.AsSpan()) : text;
                if (i != 128 || pass == 0) { collector.Add([i], keys, query.Session); continue; }
                SqlStatementMetrics.AfterMemoryReservation = (owner, bytes) =>
                {
                    if (owner == metrics && bytes == 24 + 24 * 128) { throw SqlExecutionException.StatementMemoryBudget(grant); }
                };
                try { collector.Add([i], keys, query.Session); }
                finally { SqlStatementMetrics.AfterMemoryReservation = null; }
                collector.HasSpilled.ShouldBeTrue();
            }
            if (pass == 0)
            {
                collector.HasSpilled.ShouldBeFalse();
                expected.AddRange(collector.Finish().Select(row => (int)row[0]!));
                expected.Count.ShouldBe(420);
                continue;
            }
            await using (var result = collector.TakeSpilled([], 0, -1))
            {
                await foreach (var row in result.GetRowsAsync()) { actual.Add(row.GetInt32(0)); }
            }

            // Assert
            actual.ShouldBe(expected);
            long bytesWritten = SqlSortSpillMetrics.For(metrics).ShouldNotBeNull().PhysicalBytes;
            bytesWritten.ShouldBeGreaterThan(0);
            written ??= bytesWritten;
            bytesWritten.ShouldBe(written.Value);
            metrics.HashMemoryBytes.ShouldBe(0);
            query.AssertClean();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Cached identities bypass encoding and yield permanently at refusal")]
    public void Add_ThirdEncounter_ShouldUseAnAdmittedReferenceUntilRefusal()
    {
        // Arrange
        const long budget = 65536;
        long live = 0;
        bool refuse = false;
        var order = new SqlByteOrder([SqlByteSortCase.Key(DatabaseType.String)], bytes =>
        {
            if (refuse) { refuse = false; throw SqlExecutionException.StatementMemoryBudget(budget); }
            live += bytes;
        }, bytes => live -= bytes, default);
        string[] texts = [new('x', 1000), new('y', 1000)];

        // Act
        for (int i = 0; i < 8; i++)
        {
            order.Encode([texts[i / 4]], budget: budget).ShouldBeTrue();
            order.Add();
            order.ReusesForTest.ShouldBe(Math.Min(2, Math.Max(0, i - 1)));
            order.ReferencesForTest.ShouldBeLessThanOrEqualTo(budget / 16);
        }
        long held = order.ReferencesForTest;
        refuse = true;
        order.Encode([texts[0]], budget: budget).ShouldBeTrue();
        order.Add();
        order.Encode([texts[0]], budget: budget).ShouldBeTrue();
        order.Add();

        // Assert
        held.ShouldBeGreaterThan(2000);
        refuse.ShouldBeFalse();
        order.ReferencesForTest.ShouldBe(0);
        order.ReusesForTest.ShouldBe(3);
        order.BorrowOutput([]);
        order.ReleaseRecords();
        live.ShouldBe(32);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A volatile list key survives a refused record block without replay")]
    [InlineData(false, null)]
    [InlineData(true, 0L)]
    [InlineData(true, 2000000L)]
    public async Task ExecuteAsync_VolatileKeyBesideSharedText_ShouldEvaluateItOncePerRow(bool files, long? quota)
    {
        // Arrange
        const int grant = 196608;
        List<int> calls = [];
        await using var query = new SqlByteSortCase(files, grant, calls, quota);
        await SqlSharedKeyCases.SeedJoinAsync(query);
        await query.Session.ExecuteAsync("CREATE SEQUENCE s");
        bool refused = false;
        SqlStatementMetrics.AfterMemoryReservation = (_, bytes) =>
        {
            // Keep the block unavailable across a retry without retained references.
            if (bytes != 24 + 64 * 24 || !query.Paths.Contains("list")) { return; }
            refused = true;
            throw SqlExecutionException.StatementMemoryBudget(grant);
        };

        // Act
        SqlByteSortCase.Result result;
        try
        {
            result = await query.RunAsync("SELECT stamp(t.id) FROM b CROSS JOIN t ORDER BY b.w DESC,nextval('s') % 7,t.id");
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        refused.ShouldBeTrue();
        result.Code.ShouldBeNull();
        result.Written.ShouldBe(0);
        calls.Count.ShouldBe(180);
        calls.ShouldBe(result.Rows.Select(row => (int)row[0]!));
        var sequence = await query.RunAsync("SELECT currval('s')");
        sequence.Rows.Single()[0].ShouldBe(180L);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - An expanded record wider than a merge head can borrow its projected key")]
    public async Task Add_WideProjectedColumn_ShouldKeepTheFittingProjection()
    {
        // Arrange
        const int grant = 196608;
        await using var query = new SqlByteSortCase(true, grant);
        await query.StartAsync();
        var metrics = new SqlStatementMetrics();
        var key = SqlByteSortCase.Key(DatabaseType.String, slot: 1);
        using var collector = new SqlRowCollector([key], null, null, null, default, metrics, grant, catalog: query.Catalog);
        string text = new('x', 39000);

        // Act
        for (int i = 0; i < 180; i++)
        {
            var keys = collector.Keys();
            keys[0] = text;
            collector.Add([i, text], keys, query.Session);
        }

        // Assert
        collector.HasSpilled.ShouldBeFalse();
        collector.Finish().Select(row => (int)row[0]!).ShouldBe(Enumerable.Range(0, 180));
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A second refusal during value recovery preserves the complete volatile prefix")]
    public async Task ExecuteAsync_RefusedValueRecovery_ShouldNotReplayTheRestOfThePrefix()
    {
        // Arrange
        const int grant = 196608;
        List<int> calls = [];
        await using var query = new SqlByteSortCase(true, grant, calls);
        await query.StartAsync();
        await query.Session.ExecuteAsync("CREATE TABLE t(id INT)");
        await query.Session.ExecuteAsync("INSERT INTO t SELECT i FROM generate_series(1,180) g(i)");
        await query.Session.ExecuteAsync("CREATE SEQUENCE s");
        bool block = false, entry = false;
        SqlStatementMetrics.AfterMemoryReservation = (_, bytes) =>
        {
            if (!query.Paths.Contains("list")) { return; }
            // The pending key rules out a direct file handoff. Refuse the
            // first value entry while 64 evaluated keys remain in the order.
            if (bytes == 24 + 64 * 24) { block = true; }
            else if (block && !entry) { entry = true; }
            else { return; }
            throw SqlExecutionException.StatementMemoryBudget(grant);
        };

        // Act
        SqlByteSortCase.Result result;
        try
        {
            result = await query.RunAsync("SELECT stamp(id) FROM t ORDER BY CASE WHEN id < 65 THEN 'x' " +
                "ELSE RPAD('z',20000,'z') END DESC,nextval('s') % 7,id");
        }
        finally { SqlStatementMetrics.AfterMemoryReservation = null; }

        // Assert
        var sequence = await query.RunAsync("SELECT currval('s')");
        block.ShouldBeTrue();
        entry.ShouldBeTrue();
        result.Code.ShouldBeNull();
        result.Written.ShouldBeGreaterThan(0);
        calls.Count.ShouldBe(180);
        calls.ShouldBe(result.Rows.Select(row => (int)row[0]!));
        sequence.Rows.Single()[0].ShouldBe(180L);
    }
}
