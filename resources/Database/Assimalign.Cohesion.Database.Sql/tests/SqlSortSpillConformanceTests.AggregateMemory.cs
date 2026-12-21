using System;
using System.Collections.Generic;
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
    [Fact(DisplayName = "Cohesion Test [Sql] - One integer aggregate retains the last fitting group at 64 MiB without temp space (#1849)")]
    public async Task ExecuteAsync_DefaultGroupGrant_ShouldPreserveLastCompletion()
    {
        // Arrange. Each group has one INT key, one aggregate and two output columns.
        const int maximum = 137_518;
        const long grant = 64L << 20;
        await using var engine = SqlDatabaseEngine.Create("last-group", new() { StatementMemoryBudget = grant });
        engine.TempSpace.ShouldBeNull();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE g(k INT,v INT)");
        for (int first = 0; first <= maximum; first += 1000)
        {
            await session.ExecuteAsync("INSERT INTO g VALUES" +
                string.Join(',', Enumerable.Range(first, Math.Min(1000, maximum + 1 - first)).Select(i => $"({i},{i})")));
        }

        foreach (string name in new[] { "MIN", "MAX", "SUM", "AVG", "COUNT" })
        {
            // Act
            string sql = $"SELECT k,{name}(v) FROM g WHERE k < @n GROUP BY k";
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql,
                new Dictionary<string, object?> { ["n"] = maximum });
            int rows = 0;
            await foreach (var row in result.GetRowsAsync(CancellationToken.None)) { rows++; }

            // Assert. The key, group, slot and output together leave just 80 bytes.
            rows.ShouldBe(maximum);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(maximum * (96L + 128 + 128 + 136));
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql,
                new Dictionary<string, object?> { ["n"] = maximum + 1 }));
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            _output.WriteLine($"LAST_GROUP|{name}|{rows}|{failure.Diagnostics[0].Code}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Group replay charges the same states and preserves results and metadata (#1849)")]
    [InlineData("MIN(k)", 1)]
    [InlineData("MAX(k),SUM(k),AVG(k)", 3)]
    [InlineData("COUNT(*),COUNT(k),BOOL_AND(k>0),EVERY(k>0),BOOL_OR(k>0)", 5)]
    [InlineData("SUM(CAST(k AS REAL)) FILTER (WHERE k>0),AVG(CAST(k AS DOUBLE PRECISION))", 2)]
    public async Task ExecuteAsync_GroupHandoff_ShouldMatchFittingStateBytes(string calls, int count)
    {
        // Arrange. Use one row per key so every batch has a known cost independent
        // of its partition. Snapshot the ledger after the reader has been admitted.
        const long key = 96, replayEntry = 32;
        const int groups = 2048;
        string sql = $"SELECT id,{calls} FROM t GROUP BY id";
        await using var fitting = await Create("state-fit", 67108864);
        await using var spilling = await Create("state-spill", 262144);
        await using var a = await (await fitting.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await spilling.CreateDatabaseAsync("db")).CreateSessionAsync();
        await Seed(a, groups);
        await Seed(b, groups);
        SqlStatementMetrics? ledger = null;
        long inputBytes = 0, fittingBytes = 0, baseline = -1, replayed = 0;
        var batches = new List<(long Groups, long Bytes)>();
        try
        {
            SqlStatementMetrics.AfterMemoryReservation = (metrics, _) => ledger = metrics;
            SqlPlanExecutor.ObserveHashSpill = (phase, size) =>
            {
                if (phase == "group-admission") { inputBytes = 67108864 - size; }
                if (phase == "groups-live" && size == groups) { fittingBytes = ledger!.HashMemoryBytes - inputBytes; }
                if (phase == "batch") { baseline = -1; }
                if (phase == "batch-live")
                {
                    batches.Add((size, ledger!.HashMemoryBytes - baseline));
                    replayed += size;
                }
            };
            SqlPlanExecutor.ObserveHashReplay = _ => { if (baseline < 0) { baseline = ledger!.HashMemoryBytes; } };

            // Act
            await using var expected = (DatabaseResultSet)await a.ExecuteAsync(sql);
            await using var actual = (DatabaseResultSet)await b.ExecuteAsync(sql);

            // Assert
            AssertColumnMetadata(actual, expected);
            (await Rows(actual)).ShouldBe(await Rows(expected));
            SqlHashSpillMetrics.For(a.LastStatementMetrics!).ShouldBeNull();
            SqlHashSpillMetrics.For(b.LastStatementMetrics!).ShouldNotBeNull();
            fittingBytes.ShouldBe(groups * (key + 128 + count * 128));
            replayed.ShouldBeGreaterThan(0);
            foreach (var batch in batches)
            {
                (batch.Bytes - batch.Groups * replayEntry).ShouldBe(batch.Groups * (fittingBytes / groups));
            }
        }
        finally
        {
            SqlStatementMetrics.AfterMemoryReservation = null;
            SqlPlanExecutor.ObserveHashSpill = null;
            SqlPlanExecutor.ObserveHashReplay = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Grouped MIN reserves the retained payload and credits the displaced value (#1849)")]
    [InlineData("TEXT", "RPAD('z',96,'z')", "RPAD('a',64,'a')", 216, 152)]
    [InlineData("BINARY", "X'FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF'", "X'00000000000000000000000000000000'", 48, 40)]
    public async Task ExecuteAsync_GroupMinimum_ShouldRetainOnlyWinningPayload(string type, string first, string second, long initial, long payload)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("min-charge", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync($"CREATE TABLE t(k INT,v {type})");
        await session.ExecuteAsync($"INSERT INTO t VALUES(1,{first}),(1,{second}),(1,NULL),(1,{first})");

        // Act. HAVING removes the result so it cannot hide a missing state charge.
        SqlStatementMetrics? ledger = null;
        long retained = 0;
        try
        {
            SqlStatementMetrics.AfterMemoryReservation = (metrics, _) => ledger = metrics;
            SqlPlanExecutor.ObserveHashSpill = (phase, _) =>
            {
                if (phase == "groups-live") { retained = ledger!.HashMemoryBytes; }
            };
            await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT k FROM t GROUP BY k HAVING MIN(v) IS NULL");

            // Assert
            (await Rows(result)).ShouldBeEmpty();
            retained.ShouldBe(96 + 128 + 128 + payload - 32);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(96 + 128 + 128 + initial - 32);
            session.LastStatementMetrics.HashMemoryBytes.ShouldBe(0);
        }
        finally
        {
            SqlStatementMetrics.AfterMemoryReservation = null;
            SqlPlanExecutor.ObserveHashSpill = null;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Exact statistics keep signed totals across cancellation and opposite extremes (#1849)")]
    public async Task ExecuteAsync_ExactStatistics_ShouldPreserveSignedExtremes()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("exact-statistics", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(g INT,v DECIMAL)");
        await session.ExecuteAsync("INSERT INTO t VALUES(1,@low),(1,@near),(2,@low),(2,@high),(3,@high),(3,@low)",
            new Dictionary<string, object?> { ["low"] = decimal.MinValue, ["near"] = decimal.MinValue + 2, ["high"] = decimal.MaxValue });

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT g,STDDEV_POP(v) FROM t GROUP BY g ORDER BY g");
        var rows = await Rows(result);

        // Assert
        rows.Length.ShouldBe(3);
        rows[0].Cells[1].ShouldBe(1m);
        rows[1].Cells[1].ShouldBe(decimal.MaxValue);
        rows[2].Cells[1].ShouldBe(decimal.MaxValue);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Group text survives multiple append buffer flushes and NULL inputs (#1849)")]
    public async Task ExecuteAsync_GroupedString_ShouldPreserveDelimiterAcrossFlushes()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("string-append", new());
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(g INT,id INT,v TEXT)");
        string chunk = new string('x', 1023);
        await session.ExecuteAsync("INSERT INTO t VALUES(1,0,NULL),(1,1,'a'),(1,2,@x),(1,3,@x),(1,4,NULL),(1,5,@x),(1,6,@x),(1,7,'b')",
            new Dictionary<string, object?> { ["x"] = chunk });

        // Act
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(
            "SELECT STRING_AGG(v,','),LISTAGG(v,',') WITHIN GROUP (ORDER BY id) FROM t GROUP BY g");

        // Assert
        string expected = $"a,{chunk},{chunk},{chunk},{chunk},b";
        (await Rows(result)).ShouldHaveSingleItem().Cells.ShouldBe(new object?[] { expected, expected });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Aggregate results and columns match across grants and output spills (#1849)")]
    [InlineData("group")]
    [InlineData("scalar")]
    [InlineData("empty")]
    [InlineData("distinct")]
    [InlineData("ordered")]
    [InlineData("window")]
    public async Task ExecuteAsync_AggregateForms_ShouldPreserveRowsAndColumns(string form)
    {
        // Arrange. Only eligible functions can hand off hash state. For the full
        // catalog, spill a sort over the completed results instead.
        await using var fitting = await Create("aggregate-fit", 67108864);
        await using var spilling = await Create("aggregate-sort", 262144);
        await using var a = await (await fitting.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await spilling.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { a, b })
        {
            await session.ExecuteAsync("CREATE TABLE vals(g INT,id INT,v INT)");
            await session.ExecuteAsync("INSERT INTO vals VALUES(1,1,-3),(1,2,5),(1,3,5),(2,4,NULL)");
            await session.ExecuteAsync("CREATE TABLE copies(n INT)");
            await session.ExecuteAsync("INSERT INTO copies VALUES" + string.Join(',', Enumerable.Range(1, 192).Select(i => $"({i})")));
        }
        string distinct = form == "distinct" ? "DISTINCT " : "";
        string order = form == "ordered" ? " ORDER BY id DESC" : "";
        string window = form == "window" ? " OVER (PARTITION BY g)" : "";
        var calls = new List<string>();
        var collections = new List<string>();
        foreach (object[] row in GroupFunctions())
        {
            string name = (string)row[0];
            string call = name switch
            {
                "BOOL_AND" or "BOOL_OR" or "EVERY" => $"{name}({distinct}v>0{order})",
                "STRING_AGG" => $"STRING_AGG({distinct}CAST(v AS TEXT),','{order})",
                "LISTAGG" => $"LISTAGG({distinct}CAST(v AS TEXT),',') WITHIN GROUP (ORDER BY CAST(v AS TEXT))",
                "JSONB_OBJECT_AGG" => $"JSONB_OBJECT_AGG({distinct}id,v{order})",
                "JSON_OBJECTAGG" => "JSON_OBJECTAGG(id : v)",
                "JSON_ARRAYAGG" => $"JSON_ARRAYAGG(v{order})",
                _ => $"{name}({distinct}v{order})",
            };
            string expression = call + window;
            if (name == "ARRAY_AGG") { expression = $"CAST({expression} AS TEXT)"; }
            if (name is "JSON_ARRAYAGG" or "JSON_OBJECTAGG" or "JSONB_AGG" or "JSONB_OBJECT_AGG" or "ARRAY_AGG")
            { collections.Add($"{expression} AS j{collections.Count}"); }
            else { calls.Add($"{expression} AS c{calls.Count}"); }
        }
        string key = form switch { "window" => "id", "scalar" or "empty" => "0", _ => "g" };
        string tail = form switch { "window" or "scalar" => "", "empty" => " WHERE id<0", _ => " GROUP BY g" };
        // SQL/JSON and array expressions do not grant spill permission. Check them
        // at both grants directly, including the NULL-only group and the empty frame.
        string collectionSql = $"SELECT {key} AS k,{string.Join(',', collections)} FROM vals{tail} ORDER BY k";
        await using var reference = (DatabaseResultSet)await a.ExecuteAsync(collectionSql);
        await using var constrained = (DatabaseResultSet)await b.ExecuteAsync(collectionSql);
        AssertColumnMetadata(constrained, reference);
        (await Rows(constrained)).ShouldBe(await Rows(reference));

        string query = $"SELECT {key} AS k,{string.Join(',', calls)} FROM vals{tail}";
        string sql = $"SELECT d.*,RPAD(CAST(n AS TEXT),1024,'x') AS pad FROM ({query}) d CROSS JOIN copies ORDER BY n DESC,d.k";

        // Act
        await using var expected = (DatabaseResultSet)await a.ExecuteAsync(sql);
        await using var actual = (DatabaseResultSet)await b.ExecuteAsync(sql);

        // Assert
        AssertColumnMetadata(actual, expected);
        var rows = await Rows(actual);
        rows.Length.ShouldBe(192 * (form switch { "window" => 4, "scalar" or "empty" => 1, _ => 2 }));
        rows.ShouldBe(await Rows(expected));
        SqlSortSpillMetrics.For(a.LastStatementMetrics!).ShouldBeNull();
        SqlSortSpillMetrics.For(b.LastStatementMetrics!)!.Runs.ShouldBeGreaterThan(0);
    }
}
