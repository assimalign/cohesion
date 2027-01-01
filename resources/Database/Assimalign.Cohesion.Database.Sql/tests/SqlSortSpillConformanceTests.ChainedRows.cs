using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Spill operators retain mixed short and chained records in encounter order (#1875)")]
    [InlineData(16383)]
    [InlineData(16384)]
    [InlineData(16385)]
    [InlineData(32768)]
    [InlineData(65536)]
    [InlineData(1000000)]
    public async Task ExecuteAsync_ChainedRows_ShouldMatchInMemory(int size)
    {
        // Arrange
        long grant = 26L * size + 163840;
        await using var reference = await Create("reference", 536870912);
        await using var spilled = await Create("spilled", grant, quota: 536870912);
        await using var a = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        a.Database.Catalog.ForceRowWindowsForTest = true;
        await using var b = await (await spilled.CreateDatabaseAsync("db")).CreateSessionAsync();
        b.Database.Catalog.ForceRowWindowsForTest = true;
        await Seed(a, 32);
        await Seed(b, 32);
        // The TEXT tag and lengths occupy ten bytes. RPAD checks the worst
        // case UTF-16 width, so construct the million-byte value in two halves.
        string Payload(string id)
        {
            int length = size - 10;
            string prefix = $"RPAD(CAST({id} AS TEXT),{(length + 1) / 2},'abcdefg')";
            return $"CASE WHEN {id}%5=0 THEN CAST({id} AS TEXT) ELSE {prefix} || RPAD('x',{length / 2},'abcdefg') END";
        }
        string value = Payload("id");
        string repeated = Payload("(id%23)");
        foreach (var session in new[] { a, b })
        {
            await session.ExecuteAsync($"CREATE TABLE w(id INT,v TEXT GENERATED ALWAYS AS ({value}) VIRTUAL)");
            await session.ExecuteAsync("INSERT INTO w(id) VALUES" + string.Join(',', Enumerable.Range(0, 32).Select(i => $"({i})")));
        }
        string side = $"(SELECT id,{value} AS v FROM t)";
        string left = $"SELECT {value} AS v FROM t";
        string duplicates = $"SELECT {repeated} AS v FROM t";
        string right = $"{duplicates} WHERE id%2=0";
        (string Name, string Phase, string Sql)[] cases =
        [
            ("output", "output-spool", left),
            ("sort", "complete", $"{left} ORDER BY id%3"),
            ("limit", "complete", $"{left} ORDER BY id%3 DESC LIMIT 27 OFFSET 2"),
            ("aggregate", "partitioned", $"SELECT {repeated},COUNT(*) FROM t GROUP BY {repeated}"),
            ("distinct", "partitioned", $"SELECT DISTINCT {repeated} FROM t"),
            ("build", "join-partitioned", $"SELECT t.id,r.v FROM t LEFT JOIN {side} r ON t.id=r.id"),
            ("probe", "staged-drained", $"SELECT l.v,t.id FROM {side} l FULL JOIN {side} t ON t.id=l.id"),
            ("inner", "join-inner", $"SELECT r.v FROM u CROSS JOIN {side} r"),
            ("union", "set-operation", $"{duplicates} UNION {right}"),
            ("union-all", "set-operation", $"{duplicates} UNION ALL {right}"),
            ("intersect", "set-selected", $"{duplicates} INTERSECT {right}"),
            ("intersect-all", "set-selected", $"{duplicates} INTERSECT ALL {right}"),
            ("except", "set-selected", $"{duplicates} EXCEPT {right}"),
            ("except-all", "set-selected", $"{duplicates} EXCEPT ALL {right}"),
            ("window", "window-partition-sealed", $"SELECT v,ROW_NUMBER() OVER(ORDER BY id DESC) FROM {side} w"),
            ("computed", "output-spool", "SELECT v,ROW_NUMBER() OVER(ORDER BY id DESC) FROM w"),
            ("frame", "window-frame", $"SELECT id,STRING_AGG(CAST(id AS TEXT),',' ORDER BY v) OVER() FROM w"),
            ("recursive", "recursive-sealed", $"WITH RECURSIVE r(n,v) AS (SELECT 0,'abc' UNION SELECT n+1,{Payload("n")} FROM r WHERE n<31) SELECT LENGTH(v) FROM r"),
            ("membership", "hash-index-probe", $"SELECT 'abc' IN ({left})"),
            ("ctas", "complete", $"CREATE TABLE copied AS SELECT id,{value} AS v FROM t ORDER BY id%3")
        ];
        foreach (var (name, phase, sql) in cases)
        {
            var events = new HashSet<string>();
            int writes = 0;
            BeforeWrite(reference.TempSpace!, () => writes++);
            try
            {
                // Act
                await using var expected = await Run(a);
                var rows = await Rows(expected);
                writes.ShouldBe(0, name);
                SqlRowCollector.ObserveSpill = stage => events.Add(stage);
                SqlRowCollector.ObserveBuffer = (stage, _) => events.Add(stage);
                SqlPlanExecutor.ObserveHashSpill = (stage, _) => events.Add(stage);
                await using var actual = await Run(b);

                // Assert
                (await Rows(actual)).ShouldBe(rows, name);
                actual.Columns.Select(c => (c.Name, c.Type, c.IsNullable, c.MaxLength))
                    .ShouldBe(expected.Columns.Select(c => (c.Name, c.Type, c.IsNullable, c.MaxLength)), name);
                events.ShouldContain(phase, name);
                if (name == "probe") { events.ShouldContain("join-partitioned"); }
                if (name is "window" or "computed" or "frame") { events.ShouldContain("window-input"); }
                _output.WriteLine($"CHAIN|{size}|{name}|{phase}|rows={rows.Length}");
            }
            finally
            {
                BeforeWrite(reference.TempSpace!, null);
                SqlRowCollector.ObserveSpill = null;
                SqlRowCollector.ObserveBuffer = null;
                SqlPlanExecutor.ObserveHashSpill = null;
            }
            TempBytes(spilled.TempSpace!).ShouldBe(0);
            Files(spilled).ShouldBe(0);
            b.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            b.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);

            async Task<DatabaseResultSet> Run(SqlDatabaseSession session)
            {
                if (name == "ctas") { await session.ExecuteAsync(sql); }
                return (DatabaseResultSet)await session.ExecuteAsync(name == "ctas" ? "SELECT id FROM copied" : sql);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A wider sort suffix preserves earlier ties across a change of fan-in (#1875)")]
    public async Task ExecuteAsync_ChainedSuffix_ShouldKeepStableOrder()
    {
        // Arrange. Spill a narrow prefix first. The final row cannot use
        // the initial sixteen-way merge stride and ties an earlier key.
        const string query = "SELECT id,RPAD('x',CASE WHEN id=3999 THEN 65526 ELSE 80 END,'y') FROM t ORDER BY id%3";
        await using var engine = await Create("late", 524288);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session);

        // Act
        await using (var result = (DatabaseResultSet)await session.ExecuteAsync(query))
        {
            // Assert
            result.ShouldBeOfType<SqlSpilledResultSet>();
            var rows = await Rows(result);
            rows.Select(row => (int)row.Cells[0]!).ShouldBe(Enumerable.Range(0, 4000).OrderBy(id => id % 3));
            rows.Single(row => (int)row.Cells[0]! == 3999).Cells[1].ShouldBe("x" + new string('y', 65525));
        }
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Cancellation within a logical row releases all run pages (#1875)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ChainedCancellation_ShouldReleasePages(bool reading)
    {
        // Arrange
        await using var engine = await Create("chain-cancel", 524288);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 12);
        using var cancellation = new CancellationTokenSource();
        int pages = 0;
        void Cancel() { if (++pages == 4) { cancellation.Cancel(); } }
        if (reading) { BeforeRead(engine.TempSpace!, Cancel); }
        else { BeforeWrite(engine.TempSpace!, Cancel); }
        try
        {
            // Act
            await Should.ThrowAsync<OperationCanceledException>(async () =>
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                    "SELECT RPAD(CAST(id AS TEXT),65526,'x') FROM t", cancellationToken: cancellation.Token);
                await Rows(result, cancellation.Token);
            });
        }
        finally { BeforeRead(engine.TempSpace!, null); BeforeWrite(engine.TempSpace!, null); }

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Sequential spill succeeds exactly at its page quota (#1875)")]
    public async Task ExecuteAsync_ChainedOutput_ShouldRequireExactPhysicalPages()
    {
        // Arrange. One TEXT cell adds ten codec bytes. The run adds a single length.
        const int rows = 12, length = 65536, payload = StorageTempSpace.PageSize - 32;
        const long pages = (rows * (length + 4L) + payload - 1) / payload;
        const string query = "SELECT RPAD(CAST(id AS TEXT),65526,'x') FROM t";
        foreach (long quota in new[] { pages - 1, pages })
        {
            await using var engine = await Create($"pages-{quota}", 524288, quota: quota * StorageTempSpace.PageSize);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await Seed(session, rows);

            // Act / Assert
            if (quota < pages)
            {
                var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query));
                failure.Diagnostics[0].Code.ShouldBe("CK05002");
            }
            else
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(query);
                TempBytes(engine.TempSpace!).ShouldBe(pages * StorageTempSpace.PageSize);
                (await Rows(result)).Length.ShouldBe(rows);
            }
            TempBytes(engine.TempSpace!).ShouldBe(0);
            Files(engine).ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An unreadable temp row names its size and budget before quota admission (#1875)")]
    [InlineData("")]
    [InlineData(" ORDER BY id")]
    public async Task ExecuteAsync_OverBudgetRow_ShouldReportSizeAndGrant(string order)
    {
        // Arrange
        await using var engine = await Create("over-budget", 49152, quota: 0);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(session, 1);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("SELECT RPAD(CAST(id AS TEXT),65526,'x') FROM t" + order));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS05067");
        failure.Diagnostics[0].Message!.ShouldContain("65536");
        failure.Diagnostics[0].Message!.ShouldContain("49152");
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A chained window reader pays for the whole destination until disposal (#1875)")]
    public async Task Read_ChainedWindowRun_ShouldChargeLargestRecord()
    {
        // Arrange
        const long grant = 524288;
        await using var engine = await Create("read-charge", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        using var spool = new SqlWindowInputSpool(metrics, grant, session, default);
        using var statement = spool.Statement;
        object?[] wide = [new string('x', 65526)];
        spool.Append(["small"], default);
        spool.Append(wide, default);
        spool.Seal(default);

        // Act
        using (var reader = spool.Read(default).GetEnumerator())
        {
            reader.MoveNext().ShouldBeTrue();

            // Assert
            metrics.PlainSelectMemoryBytes.ShouldBe(StorageTempSpace.PageSize + 65536L + 256 + 2 * SqlTempRowCodec.DecodedBytes(wide));
            reader.MoveNext().ShouldBeTrue();
            reader.Current.ShouldBe(wide);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }
}
