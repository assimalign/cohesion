using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Testing;

using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapPool;
using static Assimalign.Cohesion.Database.Sql.Tests.TestObjects.SqlHeapAcceptance;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSelectRetentionTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - SELECT retention: DISTINCT stops at the first hash failure (#1776)")]
    public async Task ExecuteAsync_DistinctHashFailure_ShouldStopAtBadValue()
    {
        // Arrange: a fixed collation rejects the invalid scalar only when it hashes the result.
        var calls = new List<long>();
        var builder = SqlDatabaseEngine.CreateBuilder("retention-distinct-fault");
        builder.Functions.Add(SqlScalarFunction.Create("bad_text", (long value) =>
        { calls.Add(value); return value == 1 ? "\ud800" : "valid"; }));
        builder.Functions.Add(SqlScalarFunction.Create("record_call", (long value) => { calls.Add(value); return value; }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE SEQUENCE s");
        await Execute(session, "CREATE TABLE t(k INT)");
        await Execute(session, "CREATE TABLE u(k INT)");
        await Execute(session, "INSERT INTO t VALUES(1),(2),(3)");
        await Execute(session, "INSERT INTO u VALUES(1)");
        var parameters = new Dictionary<string, object?> { ["bad"] = "\ud800" };
        foreach (var shape in new[]
        {
            ("SELECT DISTINCT bad_text(k),nextval('s') FROM t LIMIT 1", 4L),
            ("SELECT DISTINCT bad_text(k),nextval('s') FROM t LIMIT 0", 4L),
            ("SELECT DISTINCT @bad FROM t a CROSS JOIN u b WHERE record_call(a.k)>0", 1L),
        })
        {
            foreach (bool baseline in new[] { true, false })
            {
                database.Definitions.ForceSelectRetentionBasePath = baseline;
                await Execute(session, "ALTER SEQUENCE s RESTART WITH 1");
                calls.Clear();

                // Act
                if (shape.Item1.EndsWith("LIMIT 0", StringComparison.Ordinal))
                {
                    (await Rows(session, shape.Item1)).ShouldBeEmpty();
                    calls.ShouldBeEmpty();
                    (await Rows(session, "SELECT nextval('s')")).ShouldBe([[1L]]);
                    continue;
                }
                var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                    await session.ExecuteAsync(shape.Item1, parameters, CancellationToken.None));

                // The forced collector projects all rows before it hashes. Streaming hashes the first row immediately.
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05060");
                failure.InnerException.ShouldBeOfType<DatabaseTypeException>();
                calls.ShouldBe(baseline ? [1L, 2L, 3L] : [1L], shape.Item1);
                (await Rows(session, "SELECT nextval('s')")).ShouldBe([[baseline || shape.Item2 == 1 ? shape.Item2 : 2L]]);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - SELECT retention: wide grouped write sources stream their input and keep exact effects (#1776)")]
    [InlineData("UPDATE t SET total=g.s FROM (SELECT doc,SUM(v) AS s FROM u GROUP BY doc) g WHERE t.doc=g.doc", 5)]
    [InlineData("DELETE FROM t USING (SELECT doc,SUM(v) AS s FROM u GROUP BY doc) g WHERE t.doc=g.doc", -1)]
    [InlineData("MERGE INTO t USING (SELECT doc,SUM(v) AS s FROM u GROUP BY doc) g ON t.doc=g.doc WHEN MATCHED THEN UPDATE SET total=g.s", 5)]
    public async Task ExecuteAsync_WideGroupedDml_ShouldKeepExpectedEffects(string sql, int expected)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("retention-writes", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string key = new('q', 200);
        await Execute(session, "CREATE TABLE t(doc TEXT,total BIGINT)");
        await Execute(session, "CREATE TABLE u(doc TEXT,v INT)");
        await Execute(session, $"INSERT INTO t VALUES('{key}',0),('other',7)");
        await Execute(session, $"INSERT INTO u VALUES('{key}',2),('{key}',3)");
        var paths = new List<(string Name, bool Pipeline)>();
        database.Definitions.ObserveSelectRetention = (name, pipeline, _) => paths.Add((name, pipeline));

        // Act
        var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

        // Assert: the source is a query of its own, so its groups read one row at a time.
        result.AffectedCount.ShouldBe(1);
        paths.ShouldContain(("group-input", true));
        paths.ShouldNotContain(("group-input", false));
        var rows = await Rows(session, "SELECT doc,total FROM t ORDER BY total");
        if (expected < 0) { rows.ShouldBe([["other", 7L]]); }
        else { rows.ShouldBe([[key, (long)expected], ["other", 7L]]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SELECT retention: prior evaluation regressions retain hand-computed results and calls (#1776)")]
    public async Task ExecuteAsync_EvaluationRegressions_ShouldKeepExpectedValues()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("retention-evaluation", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE SEQUENCE s");
        await Execute(session, "CREATE TABLE t(k INT,x BIGINT)");
        await Execute(session, "CREATE TABLE u(v INT)");
        await Execute(session, "INSERT INTO t VALUES(1,0),(2,0),(3,0)");
        await Execute(session, "INSERT INTO u VALUES(1)");

        // Act / Assert: each statement materializes the independent derived body once.
        await Execute(session, "UPDATE t SET x=(SELECT MAX(d.n) FROM (SELECT nextval('s') AS n FROM u) d WHERE t.k>0)");
        (await Rows(session, "SELECT x FROM t ORDER BY k")).ShouldBe([[1L], [1L], [1L]]);
        await Execute(session, "ALTER SEQUENCE s RESTART WITH 1");
        (await Rows(session, "SELECT (SELECT MAX(d.n) FROM (SELECT nextval('s') AS n FROM u) d WHERE t.k>0) FROM t ORDER BY k"))
            .ShouldBe([[1L], [1L], [1L]]);
        (await Rows(session, "SELECT nextval('s')")).ShouldBe([[2L]]);
        await Execute(session, "ALTER SEQUENCE s RESTART WITH 1");
        (await Rows(session, "SELECT DISTINCT nextval('s') FROM t LIMIT 1")).ShouldBe([[1L]]);
        (await Rows(session, "SELECT nextval('s')")).ShouldBe([[2L]]);
        (await Rows(session, "SELECT DISTINCT 10/(k-2) FROM t LIMIT 1")).ShouldBe([[-10]]);
        await Execute(session, "CREATE TABLE duplicates(k INT,c1 INT)");
        await Execute(session, "INSERT INTO duplicates VALUES(1,5),(1,0),(2,3)");
        (await Rows(session, "SELECT DISTINCT k FROM duplicates ORDER BY c1 LIMIT 1")).ShouldBe([[1]]);
        await Execute(session, "ALTER SEQUENCE s RESTART WITH 1");
        foreach (bool baseline in new[] { true, false })
        {
            database.Definitions.ForceSelectRetentionBasePath = baseline;
            await Execute(session, "ALTER SEQUENCE s RESTART WITH 1");
            (await Rows(session, "SELECT nextval('s') FROM t GROUP BY k ORDER BY (SELECT v FROM u WHERE t.k>0) LIMIT 0")).ShouldBeEmpty();
            (await Rows(session, "SELECT nextval('s')")).ShouldBe([[1L]]);
        }
        database.Definitions.ForceSelectRetentionBasePath = false;
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY,note TEXT)");
        await Execute(session, "CREATE TABLE b(aid INT)");
        await Execute(session, "INSERT INTO a VALUES(1,'one'),(2,'two')");
        await Execute(session, "INSERT INTO b VALUES(2),(3),(1)");
        // Rows pin; SQ-L1b carries this RIGHT JOIN seek's charge boundary.
        (await Rows(session, "SELECT a.note FROM a RIGHT JOIN b ON a.id=b.aid")).ShouldBe([["two"], [null], ["one"]]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SELECT retention: binary keys and MIN/MAX detach cells across storage pages (#1776)")]
    public async Task ExecuteAsync_BinaryAcrossPages_ShouldKeepExpectedExtrema()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("retention-binary", new());
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(k BINARY,v BINARY)");
        var keys = new[] { new byte[] { 0, 1 }, new byte[] { 0, 2 } };
        var low = new byte[512];
        var high = Enumerable.Repeat((byte)255, 512).ToArray();
        for (int i = 0; i < 128; i++)
        {
            await session.ExecuteAsync("INSERT INTO t VALUES(@key,@value)", new Dictionary<string, object?>
            { ["key"] = keys[i % 2], ["value"] = i < 2 ? low : high }, CancellationToken.None);
        }

        // Act / Assert
        foreach (bool baseline in new[] { true, false })
        {
            database.Definitions.ForceSelectRetentionBasePath = baseline;
            var groups = await Rows(session, "SELECT k,MIN(v),MAX(v),COUNT(*) FROM t GROUP BY k ORDER BY k");
            groups.Length.ShouldBe(2);
            for (int i = 0; i < groups.Length; i++)
            {
                ((byte[])groups[i][0]!).ShouldBe(keys[i]);
                ((byte[])groups[i][1]!).ShouldBe(low);
                ((byte[])groups[i][2]!).ShouldBe(high);
                groups[i][3].ShouldBe(64L);
            }
            var distinct = await Rows(session, "SELECT DISTINCT k FROM t");
            distinct.Length.ShouldBe(2);
            ((byte[])distinct[0][0]!).ShouldBe(keys[0]);
            ((byte[])distinct[1][0]!).ShouldBe(keys[1]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - SELECT retention: 262144-row inputs retain constant intermediate rows and do the same work (#1776)")]
    public async Task ExecuteAsync_LargeInput_ShouldBoundIntermediateRetention()
    {
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, ExecuteAsync_LargeInput_ShouldBoundIntermediateRetention);
            return;
        }

        // Arrange: doubling uses the statement snapshot and avoids a giant VALUES parse.
        const int count = 262144;
        int calls = 0;
        long sampledLive = 0;
        Func<long> readSample = LiveHeap.Read;
        var builder = SqlDatabaseEngine.CreateBuilder("retention-size");
        builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Functions.Add(SqlScalarFunction.Create("sample_memory", (long value) =>
        {
            if (++calls == count - 8) { sampledLive = readSample(); }
            return value;
        }));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE t(k INT)");
        await Execute(session, "CREATE TABLE one(k INT)");
        await Execute(session, "INSERT INTO one VALUES(1)");
        await Execute(session, "INSERT INTO t VALUES(1),(2),(3),(4)");
        for (int size = 4; size < count; size *= 2) { await Execute(session, "INSERT INTO t SELECT k FROM t"); }
        var observations = new Dictionary<string, int>();
        database.Definitions.ObserveSelectRetention = (name, _, retained) =>
            observations[name] = Math.Max(observations.GetValueOrDefault(name), retained);
        using var pool = new HashPoolEvents();
        using var images = new WindowPoolLease();
        images.Drain(pool);

        foreach (var shape in new[]
        {
            ("COUNT", "SELECT COUNT(*) FROM t WHERE sample_memory(k)>0", "group-input", -1),
            ("GROUP", "SELECT k,COUNT(*) FROM t WHERE sample_memory(k)>0 GROUP BY k", "group-input", -1),
            ("DISTINCT", "SELECT DISTINCT k FROM t WHERE sample_memory(k)>0", "distinct", 4),
            // Skip to the last row so the heap sample still measures a complete input.
            ("EXISTS", $"SELECT EXISTS(SELECT t.k FROM t CROSS JOIN one WHERE sample_memory(t.k)>0 OFFSET {count-1})", "join-matches", -1),
            ("scalar aggregate", "SELECT (SELECT SUM(k) FROM t WHERE sample_memory(k)>0)", "group-input", -1),
            ("join LIMIT", $"SELECT t.k FROM t CROSS JOIN one WHERE sample_memory(t.k)>0 LIMIT 10 OFFSET {count-10}", "join-matches", -1),
        })
        {
            // Act
            var batch = new Batch(pool, _output, nameof(ExecuteAsync_LargeInput_ShouldBoundIntermediateRetention));
            database.Definitions.ForceSelectRetentionBasePath = true;
            int baseObservationCapacity = observations.EnsureCapacity(0);
            var measuredBase = await batch.MeasureAsync($"shape={shape.Item1}|base=True", async readHeap =>
            {
                database.Definitions.ForceSelectRetentionBasePath = true;
                readSample = readHeap;
                observations.Clear();
                if (observations.EnsureCapacity(0) != baseObservationCapacity) { observations = new Dictionary<string, int>(baseObservationCapacity); }
                calls = 0; sampledLive = 0;
                images.Drain(pool);
                long startingLive = readHeap();
                var rows = await Rows(session, shape.Item2);
                calls.ShouldBe(count);
                return (Rows: rows, Live: sampledLive - startingLive, Retained: observations[shape.Item3],
                    Reads: session.LastStatementMetrics!.RecordsExamined, Pairs: session.LastStatementMetrics.JoinCandidatePairs);
            });
            database.Definitions.ForceSelectRetentionBasePath = false;
            var optimized = new List<Sample<(object?[][] Rows, long Live, int Retained, long Reads, long Pairs)>>();
            long afterLive = long.MaxValue;
            for (int roundIndex = 0; roundIndex < 3 && afterLive >= 2_000_000; roundIndex++)
            {
                int round = roundIndex, observationCapacity = observations.EnsureCapacity(0);
                var measured = await batch.MeasureAsync($"shape={shape.Item1}|base=False|round={round}", async readHeap =>
                {
                    database.Definitions.ForceSelectRetentionBasePath = false;
                    readSample = readHeap;
                    observations.Clear();
                    if (observations.EnsureCapacity(0) != observationCapacity) { observations = new Dictionary<string, int>(observationCapacity); }
                    calls = 0; sampledLive = 0;
                    images.Drain(pool);
                    long startingLive = readHeap();
                    var rows = await Rows(session, shape.Item2);
                    calls.ShouldBe(count);
                    return (Rows: rows, Live: sampledLive - startingLive, Retained: observations[shape.Item3],
                        Reads: session.LastStatementMetrics!.RecordsExamined, Pairs: session.LastStatementMetrics.JoinCandidatePairs);
                });
                optimized.Add(measured);
                afterLive = optimized.Min(x => x.Value.Live);
                if (afterLive < 2_000_000)
                {
                    // A contaminated early minimum must be settled before deciding
                    // whether the original up-to-three-round loop has finished.
                    await batch.SettleAsync(() => optimized.Min(x => x.Value.Live) < 2_000_000
                        ? [Ceiling("streamed early minimum", optimized.Min(x => x.Value.Live), 2_000_000, Term.Maximum(optimized), true)] : []);
                    afterLive = optimized.Min(x => x.Value.Live);
                }
            }
            await batch.CheckAsync(() => [Floor("legacy retained heap", measuredBase.Value.Live, 8_000_000, measuredBase.Term, true),
                Ceiling("streamed retained heap", optimized.Min(x => x.Value.Live), 2_000_000, Term.Maximum(optimized), true)], () =>
            {
                // Assert: bounded retention, identical rows, observations and complete work.
                var original = measuredBase.Value;
                var last = optimized[^1].Value;
                var baseline = original.Rows;
                var actual = last.Rows;
                long beforeLive = original.Live;
                afterLive = optimized.Min(x => x.Value.Live);
                int before = original.Retained;
                long reads = original.Reads, pairs = original.Pairs;
                actual.ShouldBe(baseline);
                before.ShouldBe(count);
                if (shape.Item4 >= 0)
                {
                    last.Retained.ShouldBe(shape.Item4);
                }

                beforeLive.ShouldBeGreaterThan(8_000_000);
                afterLive.ShouldBeLessThan(2_000_000);
                last.Reads.ShouldBe(reads);
                last.Pairs.ShouldBe(pairs);
                _output.WriteLine($"{shape.Item1}: retained input/results {before} -> {(shape.Item4 < 0 ? "streamed" : last.Retained.ToString())}; live-byte delta {beforeLive} -> {afterLive}; reads={reads}; pairs={pairs}");
            });
            await batch.CompleteAsync();
        }
    }
}
