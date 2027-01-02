using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Fitting EXPLAIN keeps base text and NULL actuals (#1789)")]
    [InlineData("INNER", false)]
    [InlineData("LEFT", false)]
    [InlineData("RIGHT", false)]
    [InlineData("FULL", false)]
    [InlineData("CROSS", false)]
    [InlineData("INNER", true)]
    [InlineData("LEFT", true)]
    [InlineData("RIGHT", true)]
    [InlineData("FULL", true)]
    [InlineData("CROSS", true)]
    public async Task ExecuteAsync_JoinFix3Explain_ShouldPreserveFittingText(string kind, bool temp)
    {
        // Arrange
        var builder = SqlDatabaseEngine.CreateBuilder("fix3-explain"); builder.Options.StatementMemoryBudget = 262144;
        if (temp) { builder.Options.TempDirectory = Path.Combine(_root, "explain"); }
        await using var engine = await builder.BuildAsync();
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE jl(id INT)"); await session.ExecuteAsync("CREATE TABLE jr(id INT)");
        await session.ExecuteAsync("INSERT INTO jl VALUES(1),(2)"); await session.ExecuteAsync("INSERT INTO jr VALUES(1),(2)");
        string query = $"SELECT jl.id,jr.id FROM jl {kind} JOIN jr" + (kind == "CROSS" ? "" : " ON jl.id=jr.id");
        // Act / Assert
        foreach (bool analyze in new[] { false, true })
        {
            await using var result = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN " + (analyze ? "ANALYZE " : "") + query);
            var rows = await Rows(result);
            string text = string.Join('\n', rows.Select(row => row.ToString()));
            _output.WriteLine($"FIX3_EXPLAIN|{kind}|analyze={analyze}|{text}");
            bool permitted = false;
#if !L3B_BASE
            permitted = temp && kind != "CROSS";
            if (analyze && kind != "CROSS") { text.ShouldContain("hash_status=fitting", Case.Sensitive); }
#endif
            text.ShouldContain("hash_budget=" + (permitted ? analyze ? "spill_on_refusal" : "spill_on_refusal_if_eligible" : "no_spill"), Case.Sensitive);
            if (kind != "CROSS") { text.ShouldContain("bounded in-memory hash", Case.Sensitive); }
            // Pin every rendered cell to base, apart from the explicit policy/status additions.
            foreach (var row in rows)
            {
                if (row.Cells[5] is string detail)
                { row.Cells[5] = detail.Replace("; hash_status=fitting", "", StringComparison.Ordinal)
                    .Replace("; hash_budget=spill_on_refusal_if_eligible", "; hash_budget=no_spill", StringComparison.Ordinal)
                    .Replace("; hash_budget=spill_on_refusal", "; hash_budget=no_spill", StringComparison.Ordinal); }
            }
            Fix2Fingerprint(rows).ShouldBe((kind, analyze) switch
            {
                ("INNER", false) => "D20720314C7F5C98FD1A89F93E48A2CE1341314B4B56C64A798EB13420902A82",
                ("INNER", true) => "3367EFFE6A0306B50B08F7C84C8C91949B48CE22676FFD0B9D1113F11CB5A9CC",
                ("LEFT", false) => "2F8D9A1BAA368BF03360E9ACC6C49B365DD2F1E52245943FA6C353DB8F5269CB",
                ("LEFT", true) => "8332B1C7269CD4F605F9182926376C5969D09E6F984AE31130283474FB6DF06F",
                // RIGHT lists the searched (jr,jl) order and the normalization on the step.
                ("RIGHT", false) => "10F108EF2E333C3E26BBC3E477014145E6B543C1AFF01B4F2D85205207F95558",
                ("RIGHT", true) => "EA71B098BDCFDB2AC4DCB2450DE7386BEA775712574C863701B5E3604788DFC0",
                ("FULL", false) => "44235AEB99A635B24AB75B0881D51133A73B511CE82D64C10BA29DC5FA07EAF0",
                ("FULL", true) => "A4C8A0067A78F1A2B66C6E84B3857D7B2CB8917FAF4F97CF5E02570F7FCA3D3B",
                ("CROSS", false) => "06BED787978074DDE4B5924A1316BAD1212324F4F1D1EB4CFBEEA1C488FE5EDD",
                _ => "DCC1BBAEDB560F67265AC1830D2B7185C7E3D3C7484561A17F1BADE80BF16CD4",
            });
        }
    }

#if !L3B_BASE
    [Fact(DisplayName = "Cohesion Test [Sql] - A FULL (B FULL C) yields optional memory to a starved child unmatched sort (#1789)")]
    public async Task ExecuteAsync_JoinFix3NestedFull_ShouldYieldParentArena()
    {
        // Arrange
        const long budget = 1048576;
        await using var engine = await CreateFix2("fix3-nested-sql", budget, quota: 134217728);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        await using var reference = await CreateFix2("fix3-nested-sql-reference", long.MaxValue);
        await using var a = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { a, b })
        {
            // Both sides retain the 150-column frame used to starve the child sort.
            session.Database.Catalog.ReadAllColumnsForTest = true;
            await session.ExecuteAsync("CREATE TABLE ja(id INT,payload TEXT)");
            await session.ExecuteAsync("INSERT INTO ja VALUES" + string.Join(',', Enumerable.Range(0, 250).Select(i => $"({i},'{new string('x', 2500)}')")));
            await session.ExecuteAsync("CREATE TABLE jb(id INT)");
            for (int start = 0; start < 20000; start += 200)
            { await session.ExecuteAsync("INSERT INTO jb VALUES" + string.Join(',', Enumerable.Range(start, 200).Select(i => $"({i})"))); }
            await session.ExecuteAsync("CREATE TABLE jc(id INT," + string.Join(',', Enumerable.Range(0, 150).Select(i => $"c{i} CHAR(45)")) + ")");
            var random = new Random(178911);
            var values = new List<string>();
            for (int i = 0; i < 50; i++)
            {
                var cells = new List<string>();
                for (int column = 0; column < 150; column++)
                { byte[] bytes = new byte[33]; random.NextBytes(bytes); cells.Add("'" + Convert.ToBase64String(bytes) + "x'"); }
                values.Add($"({i},{string.Join(',', cells)})");
            }
            await session.ExecuteAsync("INSERT INTO jc VALUES" + string.Join(',', values));
        }
        const string sql = "SELECT a.id,b.id,c.id FROM ja a FULL JOIN (jb b FULL JOIN jc c ON b.id=c.id) ON a.id=b.id LIMIT 1";
        await using var expected = (DatabaseResultSet)await a.ExecuteAsync(sql);
        SqlStatementMetrics? active = null; long held = 0; bool starved = false, parent = false, yielded = false;
        int partitioned = 0;
        var phases = new List<string>();
        SqlStatementMetrics.AfterMemoryReservation = (metrics, bytes) =>
        {
            active = metrics;
            if (starved || bytes != SqlHashJoinSpill.DirectoryBytes(16)) { return; }
            starved = true; held = budget - metrics.HashMemoryBytes - 45000;
            metrics.ReserveHashMemory(held, budget);
        };
        SqlPlanExecutor.ObserveHashSpill = (phase, value) =>
        {
            phases.Add(phase);
            if (phase == "join-partitioned" && ++partitioned == 1)
            {
                active!.ReleaseHashMemory(held); held = budget - active.HashMemoryBytes - 300000;
                active.ReserveHashMemory(held, budget);
            }
            if (phase == "join-handoff" && starved) { parent = true; }
            if (phase == "join-sorter-minimum" && parent) { yielded = true; }
            if (phase == "join-ordered" && held != 0) { active!.ReleaseHashMemory(held); held = 0; }
        };
        try
        {
            // Act
            var actual = (DatabaseResultSet)await b.ExecuteAsync(sql);
            try
            {
                var rows = await Rows(actual); rows.ShouldBe(await Rows(expected));
                b.LastStatementMetrics!.JoinCandidatePairs.ShouldBe(a.LastStatementMetrics!.JoinCandidatePairs);
                b.LastStatementMetrics.RecordsExamined.ShouldBe(a.LastStatementMetrics.RecordsExamined);
                _output.WriteLine($"FIX3_NESTED|digest={Fix2Fingerprint(rows)}|pairs={b.LastStatementMetrics.JoinCandidatePairs}|examined={b.LastStatementMetrics.RecordsExamined}");
            }
            finally { await actual.DisposeAsync(); }
            // Assert
            starved.ShouldBeTrue(); parent.ShouldBeTrue(); yielded.ShouldBeTrue();
            phases.IndexOf("join-seal").ShouldBeGreaterThanOrEqualTo(0);
            phases.IndexOf("join-seal").ShouldBeLessThan(phases.IndexOf("join-sorter-yield"));
            phases.ShouldContain("join-partitioned");
            phases.IndexOf("join-partitioned").ShouldBeLessThan(phases.IndexOf("join-sorter-yield"));
            phases.IndexOf("join-sorter-yield").ShouldBeLessThan(phases.IndexOf("join-sorter-minimum"));
            phases.IndexOf("join-sorter-minimum").ShouldBeLessThan(phases.IndexOf("join-match-sort-live"));
        }
        finally
        {
            active?.ReleaseHashMemory(held); SqlStatementMetrics.AfterMemoryReservation = null; SqlPlanExecutor.ObserveHashSpill = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Zero-candidate hash steps keep their policy and NULL actuals (#1789)")]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public async Task ExecuteAsync_JoinFix3UnbuiltPolicy_ShouldKeepNullActuals(bool outerRow, bool zeroLimit, bool groupedTree)
    {
        // Arrange
        await using var engine = await CreateFix2("fix3-unbuilt", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE jl(id INT)"); await session.ExecuteAsync("CREATE TABLE jr(id INT)");
        await session.ExecuteAsync("INSERT INTO jr VALUES(1)");
        await session.ExecuteAsync("CREATE TABLE jt(id INT)");
        if (outerRow) { await session.ExecuteAsync("INSERT INTO jl VALUES(2)"); }
        // Act
        string sql = groupedTree
            ? "SELECT jl.id,COUNT(*) FROM jl LEFT JOIN (jr JOIN jt ON jr.id=jt.id) ON jl.id=jr.id GROUP BY jl.id"
            : "SELECT jl.id,jr.id FROM jl LEFT JOIN jr ON jl.id=jr.id" + (zeroLimit ? " LIMIT 0" : "");
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("EXPLAIN ANALYZE " + sql);
        var rows = await Rows(result);
        string text = string.Join('\n', rows.Select(row => row.ToString()));
        _output.WriteLine("FIX3_UNBUILT|" + text);
        // Assert
        text.ShouldContain(groupedTree ? "hash_budget=spill_on_refusal;" : "hash_budget=spill_on_refusal; hash_status=fitting", Case.Sensitive);
        rows.Count(row => Equals(row.Cells[2], "JoinStep")).ShouldBe(groupedTree ? 2 : 1);
        foreach (var step in rows.Where(row => Equals(row.Cells[2], "JoinStep")))
        {
            step.Cells[5]!.ToString()!.ShouldContain("hash_budget=spill_on_refusal", Case.Sensitive);
            step.Cells[5]!.ToString()!.ShouldNotContain("spill_on_refusal_if_eligible", Case.Sensitive);
            step.Cells[7].ShouldBeNull();
        }
    }
#endif


    [Fact(DisplayName = "Cohesion Test [Sql] - A staged FULL reader can reclaim another operator's optional arena (#1789)")]
    public async Task ExecuteAsync_JoinFix3OptionalArena_ShouldYieldToStagedReader()
    {
        // Arrange
        await using var engine = await CreateFix2("fix3-optional", 262144);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        await using var reference = await CreateFix2("fix3-optional-reference", long.MaxValue);
        await using var a = await (await reference.CreateDatabaseAsync("db")).CreateSessionAsync();
        await using var b = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        foreach (var session in new[] { a, b })
        {
            session.Database.Catalog.ReadAllColumnsForTest = true;
            await session.ExecuteAsync("CREATE TABLE jl(id INT,payload TEXT)");
            await session.ExecuteAsync("INSERT INTO jl VALUES" + string.Join(',', Enumerable.Range(0, 200).Select(i => $"({i},'{new string('x', 2500)}')")));
            await session.ExecuteAsync("CREATE TABLE jr(id INT," + string.Join(',', Enumerable.Range(0, 150).Select(i => $"b{i} CHAR(30)")) + ")");
            string cells = string.Join(',', Enumerable.Repeat("'" + new string('y', 30) + "'", 150));
            await session.ExecuteAsync("INSERT INTO jr VALUES" + string.Join(',', Enumerable.Range(0, 50).Select(i => $"({i},{cells})")));
        }
        const string sql = "SELECT jl.id,jr.id FROM jl FULL JOIN jr ON jl.id=jr.id";
        await using var expected = (DatabaseResultSet)await a.ExecuteAsync(sql);
        var phases = new List<string>();
        SqlPlanExecutor.ObserveHashSpill = (phase, _) => phases.Add(phase);
        SqlRowCollector.ObserveSpill = phase => phases.Add(phase);
        // Act
        var actual = (DatabaseResultSet)await b.ExecuteAsync(sql);
        try
        {
            var rows = await Rows(actual); rows.ShouldBe(await Rows(expected));
            b.LastStatementMetrics!.JoinCandidatePairs.ShouldBe(a.LastStatementMetrics!.JoinCandidatePairs);
            b.LastStatementMetrics.RecordsExamined.ShouldBe(a.LastStatementMetrics.RecordsExamined);
            _output.WriteLine($"FIX3_OPTIONAL|digest={Fix2Fingerprint(rows)}|rows={rows.Length}|pairs={b.LastStatementMetrics.JoinCandidatePairs}|examined={b.LastStatementMetrics.RecordsExamined}");
        }
        finally { await actual.DisposeAsync(); SqlPlanExecutor.ObserveHashSpill = null; SqlRowCollector.ObserveSpill = null; }
        phases.ShouldContain("join-handoff");
        phases.IndexOf("staged-drained").ShouldBeGreaterThanOrEqualTo(0);
        phases.IndexOf("staged-drained").ShouldBeLessThan(phases.IndexOf("join-sorter-yield"));
        phases.IndexOf("join-handoff").ShouldBeLessThan(phases.IndexOf("join-sorter-yield"));
        phases.IndexOf("join-sorter-yield").ShouldBeLessThan(phases.IndexOf("join-sorter-minimum"));
    }


#if !L3B_BASE
    [Fact(DisplayName = "Cohesion Test [Sql] - A nested FULL child's unmatched minimum reclaims the parent's optional arena (#1789)")]
    public async Task Unmatched_JoinFix3NestedArena_ShouldYieldStatementExtra()
    {
        // Arrange: the two live tables are the parent build and child of A FULL (B FULL C).
        const long budget = 262144;
        await using var engine = await CreateFix2("fix3-nested", budget, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics(); var keys = new SqlHashJoinPath([0], [0], [Collation.Binary]);
        using var child = new SqlHashJoinTable(keys, metrics, budget, trackUnmatched: true);
        using var parent = new SqlHashJoinTable(keys, metrics, budget, trackUnmatched: true);
        long held = 0; bool starved = false, childSpilled = false, parentSpilled = false;
        bool yielded = false;
        SqlPlanExecutor.ObserveHashSpill = (phase, _) => { if (phase == "join-sorter-minimum") { yielded = true; } };
        try
        {
            var random = new Random(178910);
            for (int i = 0; i < 400; i++)
            {
                var bytes = new byte[384]; random.NextBytes(bytes); object?[] row = [1L, Convert.ToBase64String(bytes)];
                try { child.Add(row, CancellationToken.None); }
                catch (SqlExecutionException error) when (!childSpilled && error.Diagnostics[0].Code == "CS05067")
                { child.Spill(session, row, CancellationToken.None, error); childSpilled = true; }
            }
            SqlStatementMetrics.AfterMemoryReservation = (owner, bytes) =>
            {
                if (!ReferenceEquals(owner, metrics) || bytes != SqlHashJoinSpill.DirectoryBytes(16) || starved) { return; }
                starved = true; held = budget - metrics.HashMemoryBytes - 21000;
                metrics.ReserveHashMemory(held, budget);
            };
            child.Probe([2L], CancellationToken.None).Count().ShouldBe(0);
            SqlStatementMetrics.AfterMemoryReservation = null;
            metrics.ReleaseHashMemory(held); held = 0;
            for (int i = 0; i < 20; i++)
            {
                object?[] row = Enumerable.Repeat<object?>(true, 700).ToArray(); row[0] = 1L;
                try { parent.Add(row, CancellationToken.None); }
                catch (SqlExecutionException error) when (!parentSpilled && error.Diagnostics[0].Code == "CS05067")
                { parent.Spill(session, row, CancellationToken.None, error); parentSpilled = true; }
            }
            // Act / Assert: the child now needs M while the parent's sorter is still open.
            child.Unmatched(CancellationToken.None).Count().ShouldBe(400);
            parent.Probe([1L], CancellationToken.None).Count().ShouldBe(20);
            starved.ShouldBeTrue(); childSpilled.ShouldBeTrue(); parentSpilled.ShouldBeTrue();
            yielded.ShouldBeTrue();
        }
        finally
        {
            SqlStatementMetrics.AfterMemoryReservation = null; SqlPlanExecutor.ObserveHashSpill = null; metrics.ReleaseHashMemory(held);
            parent.Dispose(); child.Dispose(); SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose();
        }
        metrics.HashMemoryBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - CRC-valid directory range tampering refuses before probes (#1789)")]
    public async Task ExecuteAsync_JoinFix3DirectoryDamage_ShouldLocateAndRelease()
    {
        // Arrange
        await using var engine = await CreateFix2("fix3-directory-damage", 262144, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedFix2(session, 400, 512);
        bool injected = false;
        BeforeRead(engine.TempSpace!, () =>
        {
            if (injected) { return; }
            var directory = StatementRuns(engine.TempSpace!).FirstOrDefault(run => run.IsSealed && run.MaximumRecordLength == 48);
            if (directory is null) { return; }
            injected = true; // Prevent re-entry while finding a hash absent from this build.
            var hashes = new HashSet<uint>();
            var index = StatementRuns(engine.TempSpace!).Single(run => run.IsSealed && run.RecordCount == 400 && run.MaximumRecordLength != 48);
            using (var reader = index.OpenReader(8192))
            {
                byte[] frame = new byte[index.MaximumRecordLength];
                while (reader.TryRead(frame, out _)) { hashes.Add(BinaryPrimitives.ReadUInt32BigEndian(frame)); }
            }
            uint absent = 0; while (hashes.Contains(absent)) { absent++; }
            byte[] page = new byte[8192]; RandomAccess.Read(Handle(directory), page, 0);
            // Each entry remains structurally valid, but no real probe hash falls in it.
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(36), absent);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(40), absent);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(28), 0);
            uint crc = uint.MaxValue;
            foreach (byte value in page)
            { crc ^= value; for (int bit = 0; bit < 8; bit++) { crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0x82f63b78u); } }
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(28), ~crc);
            RandomAccess.Write(Handle(directory), page, 0);
        });
        try
        {
            // Act
            var error = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("SELECT jl.id,jr.id FROM jl LEFT JOIN jr ON jl.id=jr.id"));
            // Assert
            injected.ShouldBeTrue(); error.Diagnostics[0].Code.ShouldBe("CK05004");
            error.Diagnostics[0].Location.ShouldNotBeNull();
            Statements(engine.TempSpace!).ShouldBeEmpty();
        }
        finally { BeforeRead(engine.TempSpace!, null); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Wider rows and large directories pin real product reservations (#1789)")]
    [InlineData("shrink")]
    [InlineData("directory")]
    public async Task Add_JoinFix3Reservations_ShouldPinShrinkAndGrowth(string shape)
    {
        // Arrange
        long budget = shape == "shrink" ? 1048576 : 262144;
        int bound = (int)Math.Min(16384, (Math.Min(budget, int.MaxValue) - 32768) / 16 - 8192);
        long minimumGrant = SqlHashJoinSpill.BuildSorterGrant(bound);
        await using var engine = await CreateFix2("fix3-reservations", budget, quota: 67108864);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        using var table = new SqlHashJoinTable(new([0], [0], [Collation.Binary]), metrics, budget);
        var reservations = new List<long>(); bool minimum = false, spilled = false;
        SqlStatementMetrics.AfterMemoryReservation = (owner, bytes) => { if (ReferenceEquals(metrics, owner)) { reservations.Add(bytes); } };
        SqlPlanExecutor.ObserveHashSpill = (phase, value) => { minimum |= phase == "join-sorter-minimum" && value == minimumGrant; };
        long held = 0;
        try
        {
            var random = new Random(178909);
            for (int i = 0; i < (shape == "shrink" ? 1100 : 5000); i++)
            {
                var bytes = new byte[384]; random.NextBytes(bytes);
                object?[] row = [1L, shape == "shrink" ? new string('x', 512) : Convert.ToBase64String(bytes)];
                try { table.Add(row, CancellationToken.None); }
                catch (SqlExecutionException error) when (!spilled && error.Diagnostics[0].Code == "CS05067")
                { table.Spill(session, row, CancellationToken.None, error); spilled = true; reservations.Clear(); }
            }
            // Act
            if (shape == "shrink")
            {
                held = budget - metrics.HashMemoryBytes - 20000; metrics.ReserveHashMemory(held, budget);
                table.Add([1L, new string('y', 15000)], CancellationToken.None);
                metrics.ReleaseHashMemory(held); held = 0;
            }
            table.Probe([1L], CancellationToken.None).Count().ShouldBe(shape == "shrink" ? 1101 : 5000);
            // Assert
            _output.WriteLine($"FIX3_RESERVATIONS|{shape}|" + string.Join(',', reservations));
            if (shape == "shrink") { minimum.ShouldBeTrue(); reservations.Count(value => value == SqlHashJoinSpill.SorterCharge(minimumGrant)).ShouldBe(1); }
            else
            {
                foreach (int capacity in new[] { 16, 32, 64, 128, 256, 512 })
                { reservations.Count(value => value == SqlHashJoinSpill.DirectoryBytes(capacity)).ShouldBe(1); }
            }
        }
        finally
        {
            SqlStatementMetrics.AfterMemoryReservation = null; SqlPlanExecutor.ObserveHashSpill = null;
            metrics.ReleaseHashMemory(held); table.Dispose(); SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose();
        }
        metrics.HashMemoryBytes.ShouldBe(0);
    }
#endif
}
