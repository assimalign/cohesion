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
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT spill keeps the first spelling across mixed collations (#1874)")]
    public async Task ExecuteAsync_CollatedDistinctKeys_ShouldMatchFittingRepresentatives()
    {
        // Arrange
        const string sql = """
            SELECT DISTINCT i/2 AS k,
                (CASE WHEN i%2=0 THEN 'É' ELSE 'é' END) COLLATE case_insensitive AS c,
                (CASE WHEN i%2=0 THEN 'É' ELSE 'e' END) COLLATE case_accent_insensitive AS d
            FROM generate_series(0,5999) t(i) ORDER BY i DESC
            """;

        // Act. The helper checks the fitting result and observes the equality-key sort.
        var rows = await OrderedDistinctRowsAsync(sql);

        // Assert
        rows.Length.ShouldBe(3000);
        rows[0].Cells.ShouldBe(new object?[] { 2999L, "é", "e" });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT keys are prefix-free and match SQL equality in both directions (#1873)")]
    [InlineData("binary")]
    [InlineData("case_insensitive")]
    [InlineData("case_accent_insensitive")]
    public void Encode_OrderedDistinctKeys_ShouldMatchGroupComparer(string name)
    {
        // Arrange
        var collation = Collation.FromName(name);
        var comparer = new SqlPlanExecutor.GroupKeyComparer([collation]);
        SqlTempSortKeyCodec.Column[] columns = [new(false, true, collation)];
        var domains = SqlTempCodecValues.Create();
        var text = new DatabaseTypeInfo(DatabaseType.String);
        var number = new DatabaseTypeInfo(DatabaseType.Float64);
        domains.Add(new("text array", [null, SqlArray.Create(text, Array.Empty<string>()),
            SqlArray.Create(text, new string?[] { null }), SqlArray.Create(text, new[] { "é" }),
            SqlArray.Create(text, new string?[] { "é", null }), SqlArray.Create(text, new string?[] { "E", null })]));
        domains.Add(new("numeric array", [null, SqlArray.Create(number, new[] { -0d, double.NaN }),
            SqlArray.Create(number, new[] { 0d, BitConverter.UInt64BitsToDouble(0x7ff0000000000001) }),
            SqlArray.Create(number, new[] { 0d, double.PositiveInfinity })]));
        domains.Add(new("enum", [null, new SqlEnumValue("e", new SqlEnumLabel(1, "a", new byte[] { 1 })),
            new SqlEnumValue("E", new SqlEnumLabel(1, "a", new byte[] { 1 })),
            new SqlEnumValue("e", new SqlEnumLabel(2, "A", new byte[] { 1, 2 }))]));
        var buffer = new byte[8192];
        foreach (var domain in domains)
        {
            var rows = domain.Values.Select(value => new[] { value }).ToArray();
            var keys = new byte[rows.Length][];
            var families = new byte[1];
            // Act
            for (int i = 0; i < rows.Length; i++)
            {
                SqlSpilledResultSet.TryWriteDistinctKey(rows[i], columns, families, buffer, out int size).ShouldBeTrue(domain.Name);
                keys[i] = buffer[..size];
            }

            // Assert. No ordinal suffix can interleave unequal identities.
            for (int i = 0; i < rows.Length; i++)
            {
                for (int j = 0; j <= i; j++)
                {
                    bool equal = comparer.Equals(rows[i], rows[j]);
                    keys[i].AsSpan().StartsWith(keys[j]).ShouldBe(equal, domain.Name);
                    keys[j].AsSpan().StartsWith(keys[i]).ShouldBe(equal, domain.Name);
                }
            }
        }
    }

    // Literal representatives and tie slices recorded before #1873. RowValues compares
    // CLR types, decimal bits and IEEE signs, including the two representations of zero.
    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT retains the first sorted spelling, scale, zero sign and CHAR padding (#1873)")]
    [InlineData("i", 0, true, "a", "x ")]
    [InlineData("(i+2)%3,i", 1, false, "A", "x  ")]
    [InlineData("i%3 DESC,i", 0, true, "a", "x   ")]
    public async Task ExecuteAsync_OrderedDistinctRepresentatives_ShouldKeepFirst(
        string order, int scale, bool negative, string spelling, string padded)
    {
        // Arrange
        string sql = $"""
            SELECT DISTINCT i/3 AS k,
                CASE WHEN i%3=0 THEN 1 WHEN i%3=1 THEN 1.0 ELSE 1e0 END AS n,
                CASE WHEN i%3=1 THEN CAST(0.0 AS DOUBLE PRECISION) ELSE CAST(-0.0 AS DOUBLE PRECISION) END AS z,
                (CASE WHEN i%3=1 THEN 'A' ELSE 'a' END) COLLATE case_insensitive AS c,
                CASE WHEN i%3=0 THEN CAST('x' AS CHAR(2)) WHEN i%3=1 THEN CAST('x' AS CHAR(3)) ELSE CAST('x' AS CHAR(4)) END AS ch
            FROM generate_series(0,8999) t(i) ORDER BY {order}
            """;
        decimal number = scale == 1 ? 1.0m : 1m;
        double zero = negative ? -0.0 : 0.0;

        // Act / Assert
        var rows = await OrderedDistinctRowsAsync(sql);
        rows.ShouldBe(Enumerable.Range(0, 3000).Select(k => new RowValues([(long)k, number, zero, spelling, padded])));
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT paginates stable ties with projected and hidden ordering keys (#1873)")]
    [InlineData(false, "ASC NULLS FIRST", new long[] { 15, 20, 25, 30, 35, 40, 45 })]
    [InlineData(false, "DESC NULLS LAST", new long[] { 14, 17, 23, 26, 29, 32, 38 })]
    [InlineData(true, "DESC NULLS FIRST", new long[] { 15, 20, 25, 30, 35, 40, 45 })]
    [InlineData(true, "ASC NULLS LAST", new long[] { 12, 18, 21, 24, 27, 33, 36 })]
    public async Task ExecuteAsync_OrderedDistinctTies_ShouldKeepEncounterOrder(bool project, string order, long[] ids)
    {
        // Arrange
        const string key = "CASE WHEN i%5=0 THEN NULL ELSE i%3 END";
        string sql = $"SELECT DISTINCT i%3001 AS id{(project ? ", " + key + " AS tie" : "")} " +
            $"FROM generate_series(0,8999) t(i) ORDER BY {(project ? "tie" : key)} {order} LIMIT 7 OFFSET 3";

        // Act / Assert
        var rows = await OrderedDistinctRowsAsync(sql);
        rows.Select(row => (long)row.Cells[0]!).ShouldBe(ids);
        if (project) { foreach (var row in rows) { row.Cells[1].ShouldBe(order == "DESC NULLS FIRST" ? null : 0L); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT evaluates every volatile key and deferred projection once (#1873)")]
    public async Task ExecuteAsync_OrderedDistinctVolatile_ShouldPreserveCalls()
    {
        // Arrange
        const string sql = "SELECT DISTINCT stamp(i%3001) AS value FROM generate_series(0,8999) t(i) ORDER BY stamp(-i) LIMIT 7 OFFSET 3";

        // Act / Assert
        var rows = await OrderedDistinctRowsAsync(sql, calls: 18000);
        rows.Select(row => (long)row.Cells[0]!).ShouldBe(new long[] { 2994, 2993, 2992, 2991, 2990, 2989, 2988 });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT crosses the last fitting seen entry at both grants (#1873)")]
    [InlineData(262144, 4096, 1920)]
    [InlineData(67108864, 800000, 524160)]
    public async Task ExecuteAsync_OrderedDistinctBoundary_ShouldSpillOnlyOnRefusal(long grant, int count, int firstRefused)
    {
        // Arrange. One staged merge head plus the writer cost 16,429 bytes on the
        // unchanged build. Each additional distinct BIGINT cost exactly 128 bytes.
        await using var engine = await Create("distinct-capacity", grant, quota: 268435456);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceValueSortForTest = true;
        long prefix = -1;
        SqlRowCollector.ObserveBuffer = (phase, buffer) =>
        {
            if (phase == "distinct-handoff") { prefix = ((StorageTempRun)buffer).RecordCount; }
        };
        try
        {
            foreach (int classes in new[] { firstRefused - 1, firstRefused })
            {
                // Act
                string sql = $"SELECT DISTINCT i%{classes} AS id FROM generate_series(1,{count}) t(i) ORDER BY i%7";
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);

                // Assert the whole sequence without materializing half a million rows.
                result.ShouldBeOfType<SqlSpilledResultSet>();
                prefix.ShouldBe(classes == firstRefused ? firstRefused - 1L : -1L);
                var seen = new bool[classes];
                await using var rows = result.GetRowsAsync().GetAsyncEnumerator();
                int emitted = 0;
                for (int key = 0; key < 7; key++)
                {
                    for (int i = key == 0 ? 7 : key; i <= count; i += 7)
                    {
                        int value = i % classes;
                        if (seen[value]) { continue; }
                        seen[value] = true;
                        (await rows.MoveNextAsync()).ShouldBeTrue();
                        rows.Current.GetValue(0).ShouldBe((long)value);
                        emitted++;
                    }
                }
                emitted.ShouldBe(classes);
                (await rows.MoveNextAsync()).ShouldBeFalse();
            }
        }
        finally { SqlRowCollector.ObserveBuffer = null; }
        AssertDistinctReleased(engine, session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT admits the minimum physical quota and refuses one page below (#1873)")]
    [InlineData(93, false)]
    [InlineData(92, false)]
    [InlineData(92, true)]
    public async Task ExecuteAsync_OrderedDistinctQuota_ShouldChargePhysicalPages(int pages, bool operand)
    {
        // Arrange
        const string query = "SELECT DISTINCT i,i,i,i FROM generate_series(1,4096) t(i) ORDER BY i DESC";
        string sql = operand ? $"({query}) UNION ALL SELECT 1,2,3,4" : query;
        long quota = pages * StorageTempSpace.PageSize;
        await using var engine = await Create("distinct-quota", 262144, quota: quota);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceValueSortForTest = true;
        bool sorting = false;
        SqlRowCollector.ObserveSpill = phase => sorting |= phase == "distinct-keys";
        try
        {
            // Act / Assert
            if (pages == 93)
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
                (await Rows(result)).Select(r => (int)r.Cells[0]!).ShouldBe(Enumerable.Range(1, 4096).Reverse());
                SqlSortSpillMetrics.For(session.LastStatementMetrics!)!.PeakBytes.ShouldBe(quota);
            }
            else
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
                failure.Diagnostics[0].Code.ShouldBe("CK05002");
            }
            sorting.ShouldBeTrue();
        }
        finally { SqlRowCollector.ObserveSpill = null; }
        AssertDistinctReleased(engine, session);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT bounds one giant group and all singletons (#1873)")]
    [InlineData("0", 1)]
    [InlineData("i", 12000)]
    [InlineData("CASE WHEN i<8000 THEN 0 ELSE i END", 4001)]
    public async Task ExecuteAsync_OrderedDistinctSkew_ShouldMatchFitting(string expression, int count)
    {
        // Arrange
        string sql = $"SELECT DISTINCT {expression} AS n FROM generate_series(0,11999) t(i) ORDER BY i DESC";

        // Act / Assert
        var rows = await OrderedDistinctRowsAsync(sql, handoff: count != 1);
        rows.Length.ShouldBe(count);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT keeps chained keys and payloads in arrival order (#1873)")]
    [InlineData(16500)]
    [InlineData(40000)]
    public async Task ExecuteAsync_OrderedDistinctChained_ShouldPreserveWideValues(int width)
    {
        // Arrange. At 40,000 characters the decoded row and a key fit, but cannot
        // coexist with the two read heads required by the equality sort.
        string sql = $"""
            SELECT DISTINCT i%10 AS id, RPAD(CAST(i%10 AS TEXT),{width},'x') AS payload
            FROM generate_series(0,29) t(i) ORDER BY id DESC
            """;

        // Act / Assert
        var rows = await OrderedDistinctRowsAsync(sql);
        rows.Select(row => (long)row.Cells[0]!).ShouldBe(Enumerable.Range(0, 10).Reverse().Select(i => (long)i));
        ((string)rows[0].Cells[1]!).Length.ShouldBe(width);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT preserves the single oversized row refusal (#1873)")]
    public async Task ExecuteAsync_OrderedDistinctOversize_ShouldReportRowAndBudget()
    {
        // Arrange
        await using var engine = await Create("distinct-oversize", 49152, quota: 0);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "SELECT DISTINCT RPAD(CAST(i AS TEXT),65526,'x') FROM generate_series(1,1) t(i) ORDER BY i"));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05067");
        failure.Diagnostics[0].Message!.ShouldContain("65536");
        failure.Diagnostics[0].Message!.ShouldContain("49152");
        AssertDistinctReleased(engine, session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT returns the spilled scan in the original stable order (#1873)")]
    public async Task ExecuteAsync_OrderedDistinctScan_ShouldCompleteAndRewind()
    {
        // Arrange. This query used to refuse at 4,000 rows on the 256 KiB engine.
        await using var engine = await Create("distinct-scan", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);

        // Act / Assert
        await using (var reference = (DatabaseResultSet)await session.ExecuteAsync("SELECT id FROM t ORDER BY k"))
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT DISTINCT id FROM t ORDER BY k"))
        {
            result.ShouldBeOfType<SqlSpilledResultSet>();
            var expected = await Rows(reference);
            expected.Length.ShouldBe(4000);
            (await Rows(result)).ShouldBe(expected);
            (await Rows(result)).ShouldBe(expected);
        }
        AssertDistinctReleased(engine, session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT can hand off before its first seen entry (#1873)")]
    public async Task Deduplicate_OrderedDistinctFirstRow_ShouldReleaseMergeBeforeSorting()
    {
        // Arrange. Hold the rest of the statement grant as an enclosing operator
        // would. The merge and writer fit exactly. There is no room for entry one.
        const long grant = 262144;
        await using var engine = await Create("distinct-first", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        session.Database.Catalog.ForceValueSortForTest = true;
        var result = (SqlSpilledResultSet)await session.ExecuteAsync(
            "SELECT i FROM generate_series(1,46000) t(i) ORDER BY i DESC");
        var metrics = session.LastStatementMetrics!;
        long held = grant - Sorted(result)!.BufferBytes - StorageTempSpace.PageSize;
        long prefix = -1;
        SqlRowCollector.ObserveBuffer = (phase, buffer) =>
        {
            if (phase == "distinct-handoff") { prefix = ((StorageTempRun)buffer).RecordCount; }
        };
        try
        {
            metrics.ReservePlainSelectMemory(held, grant);
            // Act
            result.Deduplicate(new SqlPlanExecutor.GroupKeyComparer([Collation.Binary]), metrics, grant, CancellationToken.None);

            // Assert
            prefix.ShouldBe(0);
            metrics.HashMemoryBytes.ShouldBe(held);
            (await Rows(result)).Select(row => (int)row.Cells[0]!).ShouldBe(Enumerable.Range(1, 46000).Reverse());
        }
        finally
        {
            SqlRowCollector.ObserveBuffer = null;
            metrics.ReleasePlainSelectMemory(held);
            await result.DisposeAsync();
        }
        AssertDistinctReleased(engine, session);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT hands off on the last row after a duplicate prefix (#1873)")]
    public async Task ExecuteAsync_OrderedDistinctLastRow_ShouldIncludePendingValue()
    {
        // Arrange. Two merge heads left room for exactly 1,855 values on the base.
        const string sql = """
            SELECT DISTINCT CASE WHEN i<=2241 THEN 0 ELSE i-2241 END AS id
            FROM generate_series(1,4096) t(i) ORDER BY i
            """;
        long prefix = -1;
        SqlRowCollector.ObserveBuffer = (phase, buffer) =>
        {
            if (phase == "distinct-handoff") { prefix = ((StorageTempRun)buffer).RecordCount; }
        };
        try
        {
            // Act / Assert
            var rows = await OrderedDistinctRowsAsync(sql, forceValueSort: true);
            prefix.ShouldBe(1855);
            rows.Select(row => (long)row.Cells[0]!).ShouldBe(Enumerable.Range(0, 1856).Select(i => (long)i));
        }
        finally { SqlRowCollector.ObserveBuffer = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Ordered DISTINCT releases every file and reservation on either sort failure or cancellation (#1873)")]
    [InlineData("distinct-keys", false)]
    [InlineData("distinct-keys", true)]
    [InlineData("distinct-ordinals", false)]
    [InlineData("distinct-ordinals", true)]
    public async Task ExecuteAsync_OrderedDistinctSortFailure_ShouldReleaseBothRuns(string stage, bool cancel)
    {
        // Arrange
        await using var engine = await Create("distinct-unwind", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        using var source = new CancellationTokenSource();
        bool injected = false;
        SqlRowCollector.ObserveSpill = phase =>
        {
            if (phase != stage) { return; }
            BeforeWrite(engine.TempSpace!, () =>
            {
                injected = true;
                if (cancel) { source.Cancel(); }
                else { throw new IOException("injected DISTINCT sort write failure"); }
            });
        };
        try
        {
            // Act
            var failure = await Record.ExceptionAsync(async () => await session.ExecuteAsync(
                "SELECT DISTINCT i FROM generate_series(1,12000) t(i) ORDER BY i DESC", cancellationToken: source.Token));

            // Assert
            injected.ShouldBeTrue();
            if (cancel) { failure.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>(); }
            else { failure.ShouldBeAssignableTo<DatabaseException>().Diagnostics[0].Code.ShouldBe("CK05005"); }
        }
        finally { SqlRowCollector.ObserveSpill = null; BeforeWrite(engine.TempSpace!, null); }
        AssertDistinctReleased(engine, session);
    }

    private async Task<RowValues[]> OrderedDistinctRowsAsync(string sql, int calls = 0, bool handoff = true,
        bool forceValueSort = false)
    {
        var expectedLog = new List<long>();
        var actualLog = new List<long>();
        await using var reference = await Create("distinct-reference", 67108864, expectedLog);
        await using var engine = await Create("distinct-small", 262144, actualLog);
        await using var a = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        a.Database.Catalog.ForceValueSortForTest = true;
        b.Database.Catalog.ForceValueSortForTest = forceValueSort;
        await using var fitting = (DatabaseResultSet)await a.ExecuteAsync(sql);
        fitting.ShouldBeOfType<SqlMaterializedResultSet>();
        var expected = await Rows(fitting);
        bool sorted = false;
        SqlRowCollector.ObserveSpill = phase => sorted |= phase == "distinct-keys";
        try
        {
            await using var spilled = (DatabaseResultSet)await b.ExecuteAsync(sql);
            spilled.ShouldBeOfType<SqlSpilledResultSet>();
            sorted.ShouldBe(handoff);
            AssertColumnMetadata(spilled, fitting);
            spilled.Columns.Select(c => c.ElementType).ShouldBe(fitting.Columns.Select(c => c.ElementType));
            var rows = await Rows(spilled);
            rows.ShouldBe(expected);
            actualLog.Count.ShouldBe(calls);
            actualLog.ShouldBe(expectedLog);
            return rows;
        }
        finally
        {
            SqlRowCollector.ObserveSpill = null;
            AssertDistinctReleased(engine, b);
        }
    }

    private static void AssertDistinctReleased(SqlDatabaseEngine engine, SqlDatabaseSession session)
    {
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(engine.EngineOptions.StatementMemoryBudget);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }
}
