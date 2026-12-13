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
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapAcceptance;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapPool;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Membership and recursive spill live heap rejects retaining every input (#1789)")]
    [InlineData("IN")]
    [InlineData("> ALL")]
    [InlineData("UNION")]
    [InlineData("UNION ALL")]
    [InlineData("result")]
    public async Task ExecuteAsync_MembershipRecursiveHeap_ShouldBoundBothPopulations(string operation)
    {
        if (!SqlHeapProcess.IsChild)
        {
            await SqlHeapProcess.RunAsync(_output, ExecuteAsync_MembershipRecursiveHeap_ShouldBoundBothPopulations, operation);
            return;
        }

        // Arrange. Archive 79c035a5 refused membership after 556 examined rows,
        // UNION after 419 and UNION ALL after 496, all CS05067. At 64 MiB the
        // four table queries examined 4096 rows. The delivered recursive series
        // examined zero and returned n = 0..N-1 with 160-character padded text.
        const long grant = 262144;
        var token = CancellationToken.None;
        var builder = SqlDatabaseEngine.CreateBuilder("indexed-heap");
        builder.Options.RootPath = Path.Combine(_root, "indexed-heap");
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = 67108864;
        builder.Options.BufferPoolCapacity = 1048576;
        await using var engine = await builder.BuildAsync(token);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE keep_rows(id INT, note TEXT)", cancellationToken: token);
        for (int start = 0; start < 4096; start += 64)
        {
            string values = string.Join(',', Enumerable.Range(start, 64).Select(i => $"({i},RPAD(CAST({i} AS TEXT),160,'x'))"));
            await session.ExecuteAsync("INSERT INTO keep_rows VALUES " + values, cancellationToken: token);
        }

        using var pool = new HashPoolEvents();
        using var lease = new WindowPoolLease();
        await using var batch = new Batch(pool, _output, nameof(ExecuteAsync_MembershipRecursiveHeap_ShouldBoundBothPopulations));
        var samples = new Sample<long>[2, 2];
        bool outputSpool = operation == "result";
        bool recursive = outputSpool || operation.StartsWith("UNION", StringComparison.Ordinal);
        foreach (var (population, count) in new[] { (0, 1024), (1, outputSpool ? 8192 : 4096) })
        {
            string sql = outputSpool
                ? $"WITH RECURSIVE r(n) AS (SELECT CAST(0 AS BIGINT) UNION ALL SELECT n+1 FROM r WHERE n+1<{count}) SELECT n, RPAD(CAST(n AS TEXT),160,'x') FROM r"
                : recursive
                ? $"WITH RECURSIVE r(n,s) AS (SELECT CAST(id AS BIGINT),note FROM keep_rows WHERE id<{count} {operation} SELECT n+4096,s FROM r WHERE n=0) SELECT COUNT(*) FROM r"
                : $"SELECT '{(operation == "IN" ? "missing" : "zzzz")}' {operation} (SELECT note FROM keep_rows WHERE id<{count})";
            await WarmWindowHeapAsync(session, sql);
            for (int mutant = 0; mutant <= 1; mutant++)
            {
                // Act. Sample the live handoff, the growing writer and every active
                // tier merge. The mutant keeps the same decoded values past append.
                bool retain = mutant == 1;
                var sample = await batch.MeasureAsync($"{operation}|rows={count}|retain={retain}", async readHeap =>
                {
                    lease.Drain(pool);
                    var retained = new List<object>();
                    long before = readHeap(), peak = before;
                    int appends = 0;
                    int merges = 0;
                    bool probed = false;
                    SqlRowCollector.ObserveBuffer = (phase, value) =>
                    {
                        if (phase != (recursive ? "recursive-append" : "membership-append")) { return; }
                        if (retain) { retained.Add(value); }
                        if ((++appends & 127) == 1) { peak = Math.Max(peak, readHeap()); }
                    };
                    SqlRowCollector.ObserveSpill = phase =>
                    {
                        if (phase == "hash-index-merge") { merges++; }
                        if (!probed && phase == "hash-index-probe") { probed = true; peak = Math.Max(peak, readHeap()); }
                        if (phase is "hash-index-merge" or "recursive-sealed" or "membership-sealed")
                        { peak = Math.Max(peak, readHeap()); }
                    };
                    bool correct = true;
                    int output = 0;
                    try
                    {
                        await using var set = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
                        await foreach (var row in set.GetRowsAsync(token))
                        {
                            if (outputSpool)
                            {
                                correct &= row.GetInt64(0) == output && row.GetString(1) ==
                                    output.ToString(System.Globalization.CultureInfo.InvariantCulture).PadRight(160, 'x');
                                if (output == count - 1) { peak = Math.Max(peak, readHeap()); }
                            }
                            else { correct &= Equals(row.GetValue(0), recursive ? (object)(long)(count + 1) : operation == "> ALL"); }
                            output++;
                        }
                    }
                    finally { SqlRowCollector.ObserveSpill = null; SqlRowCollector.ObserveBuffer = null; }
                    GC.KeepAlive(retained);
                    retained.Clear();
                    retained.Capacity = 0;
                    long peakBytes = peak - Math.Min(before, readHeap());
                    // Assert
                    correct.ShouldBeTrue();
                    output.ShouldBe(outputSpool ? count : 1);
                    appends.ShouldBeGreaterThan(0);
                    if (operation is "IN" or "UNION") { merges.ShouldBeGreaterThan(0); }
                    session.LastStatementMetrics!.RecordsExamined.ShouldBe(outputSpool ? 0 : 4096);
                    session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
                    TempBytes(engine.TempSpace!).ShouldBe(0);
                    _output.WriteLine($"INDEXED_HEAP|{operation}|rows={count}|mutant={retain}|appends={appends}|merges={merges}|peak={peakBytes}");
                    return peakBytes;
                });
                samples[population, mutant] = sample;
                await batch.CheckAsync(() => retain
                    ? [Floor("retained inputs", sample.Value, grant + 65536, sample.Term, true)]
                    : [Ceiling("operator peak", sample.Value, grant + 65536, sample.Term)], () =>
                {
                    if (retain) { sample.Value.ShouldBeGreaterThan(grant + 65536); }
                    else { sample.Value.ShouldBeLessThanOrEqualTo(grant + 65536); }
                });
            }
        }
        foreach (int mutant in new[] { 0, 1 })
        {
            var small = samples[0, mutant]; var large = samples[1, mutant];
            await batch.CheckAsync(() => mutant == 0
                ? [Ceiling("operator growth", large.Value - small.Value, 131072, small.Term + large.Term, true)]
                : [Floor("retained input growth", large.Value - small.Value, 131072, small.Term + large.Term)], () =>
            {
                if (mutant == 0) { (large.Value - small.Value).ShouldBeLessThan(131072); }
                else { (large.Value - small.Value).ShouldBeGreaterThanOrEqualTo(131072); }
            });
        }
        await batch.CompleteAsync();
    }
}
