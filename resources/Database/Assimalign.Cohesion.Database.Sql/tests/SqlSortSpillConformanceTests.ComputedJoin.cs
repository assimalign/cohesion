using System;
using System.Collections.Generic;
using System.Linq;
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
    [Theory(DisplayName = "Cohesion Test [Sql] - The first failing hash operand preserves the diagnostic and preceding matches (#1850)")]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task ExecuteAsync_ComputedJoinFailure_ShouldPreserveFirstError(bool build, bool cast, bool normalized)
    {
        // The public result is materialized. Observe each qualifying row at WHERE,
        // before the statement fails and discards the result.
        var fitting = new List<long>();
        var spilling = new List<long>();
        string column = build ? "b.id" : "a.id";
        string key = cast
            ? $"CAST(CASE WHEN {column}=317 THEN 'first' WHEN {column}=318 THEN 'second' ELSE CAST({column} AS TEXT) END AS INT)"
            : $"{column}/CASE WHEN {column}=317 THEN 0 ELSE 1 END";
        string source = $"a LEFT JOIN b ON {key}={(build ? "a.id" : "b.id")}";
        string sql = $"SELECT a.id,b.id FROM {(normalized ? "(" + source + ")" : source)} WHERE stamp(a.id)>=0";

        // Act
        var expected = await Run("failure-fit", 67108864, fitting);
        var actual = await Run("failure-spill", 262144, spilling);

        // Assert
        expected.Code.ShouldBe(cast ? "CS02022" : "CS02001");
        actual.ShouldBe(expected);
        // A build failure precedes all pairs. Both readers pass each completed probe to WHERE.
        fitting.ShouldBe(build ? [] : Enumerable.Range(0, 317).Select(i => (long)i).ToArray());
        spilling.ShouldBe(fitting);

        async Task<(string? Code, string? Message, int? Start, int? End)> Run(string name, long grant, List<long> log)
        {
            await using var engine = await Create(name, grant, log);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 400, 400);
            int handoffs = 0;
            SqlPlanExecutor.ObserveHashSpill = (stage, _) => { if (stage == "join-handoff") { handoffs++; } };
            try
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
                handoffs.ShouldBe(grant == 262144 ? 1 : 0);
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                TempBytes(engine.TempSpace!).ShouldBe(0);
                Files(engine).ShouldBe(0);
                var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
                return (diagnostic.Code, diagnostic.Message, diagnostic.Start, diagnostic.End);
            }
            finally { SqlPlanExecutor.ObserveHashSpill = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Application hash operands run once across handoff, external merges and duplicate probes (#1850)")]
    public async Task ExecuteAsync_ComputedJoinCalls_ShouldEvaluateEachInputOnce()
    {
        // The indexed join merges sorted runs instead of recursively partitioning.
        // Repeated probes revisit the same build chunks, including the resident prefix.
        const int count = 1800;
        const string sql = "SELECT a.id,b.id FROM a LEFT JOIN b ON stamp(a.id)%2=(stamp(100000+b.id)-100000)%2";
        var calls = new List<long>();
        RowValues[]? expected = null;
        foreach (long grant in new long[] { 67108864, 262144 })
        {
            calls.Clear();
            await using var engine = await Create("join-calls-" + grant, grant, calls);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 4, count);

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
            var rows = await Rows(result);

            // Assert
            rows.Length.ShouldBe(2 * count);
            calls.ShouldBe(Enumerable.Range(100000, count).Concat(Enumerable.Range(0, 4)).Select(i => (long)i));
            var metrics = session.LastStatementMetrics!;
            metrics.JoinAccessPaths.ShouldBe(["join-hash"]);
            if (expected is null) { expected = rows; SqlHashSpillMetrics.For(metrics).ShouldBeNull(); }
            else
            {
                rows.ShouldBe(expected);
                var stages = SqlHashSpillMetrics.For(metrics).ShouldNotBeNull();
                stages.MergePasses.ShouldBeGreaterThanOrEqualTo(2);
                stages.ProbeChunkReads.ShouldBeGreaterThan(1);
                _output.WriteLine($"COMPUTED_CALLS|calls={calls.Count}|merges={stages.MergePasses}|reads={stages.ProbeChunkReads}");
            }
            metrics.HashMemoryBytes.ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Computed IEEE keys compare signed zeros and different NaNs across replay (#1850)")]
    public async Task ExecuteAsync_ComputedJoinFloatingKeys_ShouldUseComparisonClasses()
    {
        // Arrange
        foreach (long grant in new long[] { 67108864, 262144 })
        {
            await using var engine = await Create("computed-ieee-" + grant, grant);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 2, 400);
            foreach (string table in new[] { "a", "b" })
            {
                await session.ExecuteAsync($"ALTER TABLE {table} ADD COLUMN k DOUBLE PRECISION");
                await session.ExecuteAsync($"UPDATE {table} SET k=id");
                await session.ExecuteAsync($"UPDATE {table} SET k=@x WHERE id=0",
                    new Dictionary<string, object?> { ["x"] = table == "a" ? -0.0 : 0.0 });
                await session.ExecuteAsync($"UPDATE {table} SET k=@x WHERE id=1",
                    new Dictionary<string, object?> { ["x"] = table == "a" ? double.NaN : BitConverter.Int64BitsToDouble(0x7ff8000000000001) });
            }

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                "SELECT a.id,b.id FROM a JOIN b ON COALESCE(a.k,a.k)=COALESCE(b.k,b.k)");

            // Assert
            (await Rows(result)).ShouldBe(new RowValues[] { new([0, 0]), new([1, 1]) });
            if (grant == 262144) { SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().ProbeChunkReads.ShouldBeGreaterThan(0); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Computed join keys alone cross the grant and chain records at the exact temp quota (#1850)")]
    public async Task ExecuteAsync_ComputedJoinWideKeys_ShouldChargeMemoryAndTemp()
    {
        // The two sets of 32 INT inputs fit easily. Each computed build key occupies
        // over 16 KiB even after packing. Only the key can force a handoff.
        const string sql = "SELECT a.id,b.id FROM a FULL JOIN b ON RPAD(CAST(a.id AS TEXT),20000,'abcdefg')=RPAD(CAST(b.id AS TEXT),20000,'abcdefg')";
        RowValues[]? expected = null;
        long peak = 0;
        foreach (var (name, grant) in new[] { ("fit", 67108864), ("measure", 524288), ("exact", 524288), ("short", 524288) })
        {
            long quota = name switch { "exact" => peak, "short" => peak - StorageTempSpace.PageSize, _ => 67108864 };
            await using var engine = await Create("join-wide-" + name, grant, quota: quota);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            foreach (string table in new[] { "a", "b" })
            {
                await session.ExecuteAsync($"CREATE TABLE {table}(id INT)");
                await session.ExecuteAsync($"INSERT INTO {table} VALUES" + string.Join(',', Enumerable.Range(table == "a" ? 0 : 1, 32).Select(i => $"({i})")));
            }

            // Act / Assert
            if (name == "short")
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK05002");
            }
            else
            {
                await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
                var rows = await Rows(result);
                var metrics = session.LastStatementMetrics!;
                rows.Length.ShouldBe(33);
                if (expected is null)
                {
                    expected = rows;
                    metrics.PeakHashMemoryBytes.ShouldBeGreaterThan(32L * 40000);
                    SqlHashSpillMetrics.For(metrics).ShouldBeNull();
                }
                else
                {
                    rows.ShouldBe(expected);
                    var stages = SqlHashSpillMetrics.For(metrics).ShouldNotBeNull();
                    stages.ProbeBytesRead.ShouldBeGreaterThan(31L * 16384);
                    if (name == "measure") { peak = stages.PeakBytes; }
                    else { stages.PeakBytes.ShouldBe(quota); }
                    _output.WriteLine($"COMPUTED_WIDE|quota={quota}|tempPeak={stages.PeakBytes}|memoryPeak={metrics.PeakHashMemoryBytes}");
                }
                metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            }
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0);
            Files(engine).ShouldBe(0);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Computed key collisions still require value equality (#1850)")]
    public async Task ExecuteAsync_ComputedJoinCollision_ShouldRejectDifferentValues()
    {
        // Arrange
        var (first, second) = CollidingTimestamps();
        foreach (long grant in new long[] { 67108864, 262144 })
        {
            await using var engine = await Create("collision-" + grant, grant);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 1, 160);
            foreach (string table in new[] { "a", "b" })
            {
                await session.ExecuteAsync($"ALTER TABLE {table} ADD COLUMN k TIMESTAMP");
                await session.ExecuteAsync($"UPDATE {table} SET k=@value", new Dictionary<string, object?> { ["value"] = table == "a" ? first : second });
            }

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                "SELECT a.id,b.id FROM a LEFT JOIN b ON COALESCE(a.k,a.k)=COALESCE(b.k,b.k)");

            // Assert
            (await Rows(result)).ShouldBe(new RowValues[] { new([0, null]) });
            if (grant == 262144) { SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().ProbeChunkReads.ShouldBeGreaterThan(0); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Mixed keys and residuals preserve duplicate flags and NULL extensions (#1850)")]
    public async Task ExecuteAsync_ComputedJoinComposite_ShouldHidePrivateSlots()
    {
        // More computed keys than referenced opposite columns on each side.
        const string sql = "SELECT a.id,b.id FROM a FULL JOIN b ON a.id=b.id " +
            "AND CAST(a.id AS BIGINT)=CAST(b.id AS BIGINT) AND COALESCE(a.id,0)=COALESCE(b.id,0) AND b.id<>1";
        RowValues[]? expected = null;
        foreach (long grant in new long[] { 67108864, 262144 })
        {
            await using var engine = await Create("composite-" + grant, grant);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 3, 160);
            await session.ExecuteAsync("INSERT INTO a VALUES(NULL,NULL)");
            await session.ExecuteAsync("INSERT INTO b VALUES(NULL,NULL),(2,NULL)");

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
            var rows = await Rows(result);

            // Assert
            rows.Length.ShouldBe(164);
            rows.Take(5).ShouldBe(new RowValues[] { new([0, 0]), new([1, null]), new([2, 2]), new([2, 2]), new([null, null]) });
            rows[5].ShouldBe(new RowValues([null, 1]));
            rows[^1].ShouldBe(new RowValues([null, null]));
            if (expected is null) { expected = rows; }
            else
            {
                rows.ShouldBe(expected);
                SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().ProbeChunkReads.ShouldBeGreaterThan(0);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Chained UTF-8 frames preserve duplicate order, collisions and unmatched rows (#1851)")]
    [InlineData("INNER")]
    [InlineData("LEFT")]
    [InlineData("RIGHT")]
    [InlineData("FULL")]
    public async Task ExecuteAsync_ChainedJoinCollisions_ShouldMatchFittingWork(string kind)
    {
        // Arrange. Three UTF-8 bytes per character exceed both a fragment and
        // the decoded row charge. The cache must fall back to headers here.
        var (first, collision) = CollidingTimestamps();
        await using var fit = await Create("chain-fit", 67108864);
        await using var spill = await Create("chain-spill", 524288);
        await using var a = await (await fit.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await spill.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { a, b })
        {
            foreach (string table in new[] { "l", "r" })
            {
                await session.ExecuteAsync($"CREATE TABLE {table}(id INT,k TIMESTAMP)");
                var parameters = new Dictionary<string, object?>();
                var values = new List<string>();
                for (int i = 0; i < 52; i++)
                {
                    parameters["k" + i] = i switch
                    {
                        0 or 1 => first,
                        2 => collision,
                        3 => null,
                        _ => first.AddDays(i + (table == "l" ? 1 : 0)),
                    };
                    values.Add($"({i},@k{i})");
                }
                await session.ExecuteAsync($"INSERT INTO {table} VALUES" + string.Join(',', values), parameters);
            }
        }
        const string columns = "id,k,RPAD(CAST(id AS TEXT),6200,'界') AS pad";
        foreach (string condition in new[] { "a.k=b.k", "COALESCE(a.k,a.k)=COALESCE(b.k,b.k)" })
        {
            string sql = $"SELECT a.id,b.id,LENGTH(a.pad),LENGTH(b.pad) FROM (SELECT {columns} FROM l) a " +
                $"{kind} JOIN (SELECT {columns} FROM r) b ON {condition}";

            // Act / Assert
            await using var expected = (DatabaseResultSet)await a.ExecuteAsync(sql);
            await using var actual = (DatabaseResultSet)await b.ExecuteAsync(sql);
            (await Rows(actual)).ShouldBe(await Rows(expected));
            var metrics = b.LastStatementMetrics!;
            metrics.JoinCandidatePairs.ShouldBe(a.LastStatementMetrics!.JoinCandidatePairs);
            metrics.RecordsExamined.ShouldBe(a.LastStatementMetrics.RecordsExamined);
            SqlHashSpillMetrics.For(metrics).ShouldNotBeNull().ProbeBytesRead.ShouldBeGreaterThan(16384);
            metrics.HashMemoryBytes.ShouldBe(0);
        }
        TempBytes(spill.TempSpace!).ShouldBe(0); Files(spill).ShouldBe(0);
    }

    // Two different timestamps with one hash code. A hundred thousand values hold such a pair.
    private static (DateTime First, DateTime Second) CollidingTimestamps()
    {
        var found = new Dictionary<int, DateTime>();
        for (int second = 0; second < 1_000_000; second++)
        {
            var value = new DateTime(second * TimeSpan.TicksPerSecond);
            int hash = SqlValueComparer.GetHashCode(value, Collation.Binary);
            if (!found.TryAdd(hash, value)) { return (found[hash], value); }
        }
        throw new InvalidOperationException("No two timestamps share a hash code.");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Computed hash joins report statement quota exhaustion at the first page (#1850)")]
    [InlineData("INNER", true)]
    [InlineData("LEFT", true)]
    [InlineData("RIGHT", true)]
    [InlineData("FULL", true)]
    [InlineData("INNER", false)]
    [InlineData("LEFT", false)]
    [InlineData("RIGHT", false)]
    [InlineData("FULL", false)]
    public async Task ExecuteAsync_ComputedJoinZeroQuota_ShouldReleaseAllReservations(string kind, bool configured)
    {
        // Arrange
        await using var engine = configured ? await Create("zero-quota", 262144, quota: 0)
            : SqlDatabaseEngine.Create("no-temp", new() { StatementMemoryBudget = 262144 });
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedComputedJoin(session, 160, 160);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            $"SELECT a.id,b.id FROM a {kind} JOIN b ON a.id+0=b.id+0"));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(configured ? "CK05002" : "CS05067");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        if (configured)
        {
            TempBytes(engine.TempSpace!).ShouldBe(0);
            Files(engine).ShouldBe(0);
        }
        else { engine.TempSpace.ShouldBeNull(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A late wide probe transfers existing matches without repeating calls (#1850)")]
    [InlineData("INNER")]
    [InlineData("LEFT")]
    [InlineData("RIGHT")]
    [InlineData("FULL")]
    public async Task ExecuteAsync_ComputedJoinLateProbe_ShouldPreserveEarlierMatches(string kind)
    {
        // The first probe matches every build row while the table still fits.
        // The next key forces handoff. FULL must transfer every match flag.
        string from = kind == "RIGHT" ? "b RIGHT JOIN a" : $"a {kind} JOIN b";
        string sql = $"SELECT a.id,b.id FROM {from} ON " +
            "CASE WHEN stamp(a.id)=0 THEN a.pad ELSE RPAD('X',20000,'x') END=b.pad";
        RowValues[]? expected = null;
        foreach (var (name, grant, quota) in new[] { ("fit", 67108864, 67108864), ("spill", 262144, 67108864), ("none", 262144, 0) })
        {
            var calls = new List<long>();
            await using var engine = await Create("late-probe-" + name, grant, calls, quota: quota);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 3, 105);
            int handoff = -1;
            SqlPlanExecutor.ObserveHashSpill = (stage, _) => { if (stage == "join-handoff") { handoff = calls.Count; } };
            try
            {
                // Act / Assert
                if (quota == 0)
                {
                    var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
                    error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK05002");
                    calls.ShouldBe([0L, 1L]);
                }
                else
                {
                    await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);
                    var rows = await Rows(result);
                    calls.ShouldBe([0L, 1L, 2L]);
                    rows.Length.ShouldBe(kind == "INNER" ? 105 : 107);
                    if (expected is null) { expected = rows; }
                    else
                    {
                        rows.ShouldBe(expected);
                        SqlHashSpillMetrics.For(session.LastStatementMetrics!).ShouldNotBeNull().JoinSpilled.ShouldBeTrue();
                    }
                }
                handoff.ShouldBe(grant == 262144 ? 2 : -1);
                session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                TempBytes(engine.TempSpace!).ShouldBe(0);
                Files(engine).ShouldBe(0);
            }
            finally { SqlPlanExecutor.ObserveHashSpill = null; }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Unmatched child rows keep their buffer charges when used as computed build inputs (#1850)")]
    [InlineData("LEFT")]
    [InlineData("FULL")]
    public async Task ExecuteAsync_ComputedJoinNestedBuild_ShouldPreserveChildRows(string kind)
    {
        // Arrange. Both kinds compute the group once and build on its extended
        // rows. Keep the unmatched build rows of FULL out of the result.
        string sql = $"SELECT a.id,b.id,c.id FROM a {kind} JOIN (b LEFT JOIN c ON b.id=c.id) " +
            "ON RPAD(CAST(a.id AS TEXT),512,'abc')=RPAD(CAST(b.id AS TEXT),512,'abc')" +
            (kind == "FULL" ? " WHERE COALESCE(a.id,-1)>=0" : "");
        foreach (long grant in new long[] { 67108864, 262144 })
        {
            await using var engine = await Create("nested-computed-" + grant, grant);
            await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
            await SeedComputedJoin(session, 2, 160);
            await session.ExecuteAsync("CREATE TABLE c(id INT)");

            // Act
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql);

            // Assert
            (await Rows(result)).ShouldBe(new RowValues[] { new([0, 0, null]), new([1, 1, null]) });
            var metrics = session.LastStatementMetrics!;
            if (grant == 262144) { SqlHashSpillMetrics.For(metrics).ShouldNotBeNull().JoinSpilled.ShouldBeTrue(); }
            metrics.HashMemoryBytes.ShouldBe(0);
            metrics.PlainSelectMemoryBytes.ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A computed record too large for memory retains the memory diagnostic (#1850)")]
    [InlineData("a.pad=RPAD(CAST(b.id AS TEXT),40000,'x')")]
    [InlineData("RPAD(CAST(a.id AS TEXT),150000,'x')=b.pad")]
    public async Task ExecuteAsync_ComputedJoinOversizedRecord_ShouldRefuseMemory(string condition)
    {
        // Arrange
        await using var engine = await Create("join-too-wide", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedComputedJoin(session, 1, 10);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "SELECT a.id FROM a FULL JOIN b ON " + condition));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    private static async Task SeedComputedJoin(SqlDatabaseSession session, int probes, int builds)
    {
        // These handoff and quota cases size the grant for the padded build.
        session.Database.Catalog.ReadAllColumnsForTest = true;
        var bytes = new byte[768];
        new Random(1850).NextBytes(bytes);
        string payload = Convert.ToBase64String(bytes);
        foreach (var (table, count) in new[] { ("a", probes), ("b", builds) })
        {
            await session.ExecuteAsync($"CREATE TABLE {table}(id INT,pad TEXT)");
            for (int first = 0; first < count; first += 50)
            {
                string rows = string.Join(',', Enumerable.Range(first, Math.Min(50, count - first)).Select(i => $"({i},'{payload}')"));
                await session.ExecuteAsync($"INSERT INTO {table} VALUES" + rows);
            }
        }
    }
}
