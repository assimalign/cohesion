using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlDmlSourceMemoryTests
{
    private readonly ITestOutputHelper _output;

    public SqlDmlSourceMemoryTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT: two INT columns fit at exactly 272 bytes per row (#1828)")]
    public async Task ExecuteAsync_TwoIntInsertSource_ShouldRequire272BytesPerRow()
    {
        const int rows = 16;
        const long peak = 272 * rows;
        // An action that assigns the key keeps every row. The source releases each row as it moves.
        const string insert = "INSERT INTO dst SELECT id,k FROM src WHERE NOT EXISTS (SELECT 1 FROM dst WHERE id=0) ON CONFLICT(id) DO UPDATE SET id=0";
        foreach (long grant in new[] { peak, peak - 1 })
        {
            // Arrange
            await using var engine = SqlDatabaseEngine.Create("two-int-source", new() { StatementMemoryBudget = grant });
            TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            await session.ExecuteAsync("CREATE TABLE src(id INT,k INT)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("CREATE TABLE dst(id INT PRIMARY KEY,k INT)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("INSERT INTO dst VALUES(-1,-1)", cancellationToken: CancellationToken.None);
            await session.ExecuteAsync("INSERT INTO src VALUES" + string.Join(',', Enumerable.Range(1, rows).Select(i => $"({i},{i})")),
                cancellationToken: CancellationToken.None);

            // Act and assert
            if (grant == peak)
            {
                var result = await session.ExecuteAsync(insert, cancellationToken: CancellationToken.None);
                result.AffectedCount.ShouldBe(rows);
            }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () =>
                    await session.ExecuteAsync(insert, cancellationToken: CancellationToken.None));
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
            }
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            // The last admission replaces a 136-byte source row with a 272-byte batch row.
            metrics.PeakHashMemoryBytes.ShouldBe(grant == peak ? peak : peak - 136);
            metrics.PlainSelectMemoryBytes.ShouldBe(0);
            metrics.HashMemoryBytes.ShouldBe(0);
            if (grant < peak)
            {
                (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT id,k FROM dst"))
                    .ShouldBe(new int[][] { [-1, -1] });
            }
            var streamed = await session.ExecuteAsync("INSERT INTO dst SELECT id+100,k FROM src", cancellationToken: CancellationToken.None);
            streamed.AffectedCount.ShouldBe(rows);
            session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(272);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Literal INSERT: the shared write set keeps its original memory policy (#1828)")]
    public async Task ExecuteAsync_LiteralValues_ShouldPreserveWriteSetAdmission()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("literal-insert-grant", new() { StatementMemoryBudget = 1 });
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE TABLE dst(k INT)", cancellationToken: CancellationToken.None);

        // Act
        var result = await session.ExecuteAsync("INSERT INTO dst VALUES" + string.Join(',', Enumerable.Repeat("(1)", 256)),
            cancellationToken: CancellationToken.None);

        // Assert
        result.AffectedCount.ShouldBe(256);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.PeakHashMemoryBytes.ShouldBe(0);
        metrics.HashMemoryBytes.ShouldBe(0);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DML subquery: faults at each admission release the cache and frame (#1828)")]
    [InlineData("UPDATE dst SET id=id WHERE id IN (SELECT k FROM src) RETURNING id")]
    [InlineData("UPDATE dst SET id=id WHERE id=(SELECT k FROM src WHERE k=dst.id) RETURNING id")]
    public async Task ExecuteAsync_SubqueryInterruptedAtEachAdmission_ShouldReleaseBothCounters(string sql)
    {
        // Arrange / Act / Assert: the #1776 sweep injects an exception and cancellation
        // at each successful reservation on the same plan and checks both counters each time.
        await SqlSelectMemoryTests.VerifyEveryUnwind(sql, forceBase: false, setup: async session =>
        {
            foreach (string setup in new[] { "CREATE TABLE src(k INT)", "CREATE TABLE dst(id INT)", "INSERT INTO src VALUES(1),(2)", "INSERT INTO dst VALUES(1)" })
            {
                await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None);
            }
        });
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT: a shared wide cell fits one payload charge across the handoff (#1828)")]
    public async Task ExecuteAsync_SharedWideProjection_ShouldChargeOnePayloadAndBothRowArrays()
    {
        // Arrange: each of eight one-column arrays costs 64 B. The one 1,024-character
        // string costs 2,072 B and its identity entry costs 64 B throughout the copy.
        const long grant = 4 * 2 * 64 + 2072 + 64;
        await using var engine = SqlDatabaseEngine.Create("dml-wide-handoff", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string setup in new[] { "CREATE TABLE src(k INT)", "CREATE TABLE dst(v TEXT)", "INSERT INTO src VALUES(1),(2),(3),(4)" })
        {
            await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None);
        }
        var parameters = new Dictionary<string, object?> { ["payload"] = new string('x', 1024) };

        // Act
        var inserted = await session.ExecuteAsync("INSERT INTO dst SELECT @payload FROM src WHERE NOT EXISTS (SELECT 1 FROM dst) ON CONFLICT DO NOTHING", parameters, CancellationToken.None);

        // Assert
        inserted.AffectedCount.ShouldBe(4);
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.PeakHashMemoryBytes.ShouldBe(grant);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.HashMemoryBytes.ShouldBe(0);
        var streamed = await session.ExecuteAsync("INSERT INTO dst SELECT @payload FROM src", parameters, CancellationToken.None);
        streamed.AffectedCount.ShouldBe(4);
        session.LastStatementMetrics!.PeakHashMemoryBytes.ShouldBe(2 * 64 + 2072 + 64);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - INSERT SELECT: refusal preserves observed source effects and precedes target defaults and RETURNING (#1828)")]
    public async Task ExecuteAsync_FirstProjectedRowRefuses_ShouldConsumeOnlySourceEffects()
    {
        // Arrange
        int evaluations = 0, returned = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("dml-source-effects");
        builder.Options.StatementMemoryBudget = 2048;
        builder.Functions.Add(SqlScalarFunction.Create("observe_input", (int k) => { evaluations++; return k; }, SqlFunctionVolatility.Volatile));
        builder.Functions.Add(SqlScalarFunction.Create("observe_output", (int k) => { returned++; return k; }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        foreach (string setup in new[]
        {
            "CREATE SEQUENCE source_number START 10", "CREATE SEQUENCE target_number START 30",
            "CREATE TABLE src(k INT)", "INSERT INTO src VALUES(1),(2)",
            "CREATE TABLE dst(id INT GENERATED ALWAYS AS IDENTITY, d BIGINT DEFAULT nextval('target_number'), k INT, n BIGINT, pad TEXT)",
        })
        {
            await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None);
        }

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "INSERT INTO dst(k,n,pad) SELECT observe_input(k),nextval('source_number'),RPAD('x',4096,'x') FROM src RETURNING observe_output(id)",
            cancellationToken: CancellationToken.None));

        // Assert: the next successful insertion exposes the untouched identity and target sequence.
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        evaluations.ShouldBe(1);
        returned.ShouldBe(0);
        await session.ExecuteAsync("INSERT INTO dst(k) VALUES(9)", cancellationToken: CancellationToken.None);
        (await SqlDmlSourceMemoryFixture.ReadAsync(session, "SELECT id,d,k,currval('source_number') FROM dst"))
            .ShouldBe(new int[][] { [1,30,9,10] });
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DML source: over-grant input preserves indexes, references and prior transaction work (#1828)")]
    [InlineData(262144, "INSERT INTO target SELECT k,k+100 FROM s WHERE NOT EXISTS (SELECT 1 FROM target WHERE id=0) RETURNING id")]
    [InlineData(1048576, "DELETE FROM target WHERE id IN (SELECT -k FROM s) RETURNING id")]
    [InlineData(262144, "UPDATE target SET v=v+100 WHERE -1 NOT IN (SELECT k FROM s WHERE k>-target.id) RETURNING id")]
    public async Task ExecuteAsync_OverGrantSource_ShouldPreserveTransaction(long grant, string sql)
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("dml-refusal", new() { StatementMemoryBudget = grant });
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlDmlSourceMemoryFixture.SeedAsync(session, 16384);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS05067");
        diagnostic.Message.ShouldBe($"The statement memory budget of {grant} bytes was exceeded.");
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.PeakHashMemoryBytes.ShouldBeGreaterThan(0);
        metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
        metrics.PlainSelectMemoryBytes.ShouldBe(0);
        metrics.HashMemoryBytes.ShouldBe(0);
        await SqlDmlSourceMemoryFixture.VerifyTransactionAsync(session, database);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - INSERT SELECT: cancellation and a late unique violation release only owned bytes (#1828)")]
    [InlineData("source")]
    [InlineData("handoff")]
    [InlineData("write")]
    [InlineData("unique")]
    public async Task ExecuteAsync_InterruptedInsertSelect_ShouldReleaseChargesAndUndoWrites(string stage)
    {
        // Arrange
        const long grant = 1048576;
        const long priorReservation = 37;
        using var cancellation = new CancellationTokenSource();
        int sourceCalls = 0, admissions = 0, returningCalls = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("dml-interrupted");
        builder.Options.StatementMemoryBudget = grant;
        builder.Functions.Add(SqlScalarFunction.Create("source_probe", (int k) =>
        {
            if (++sourceCalls == 2 && stage == "source") { cancellation.Cancel(); }
            return k;
        }, SqlFunctionVolatility.Volatile));
        builder.Functions.Add(SqlScalarFunction.Create("returning_probe", (int id) =>
        {
            if (++returningCalls == 1 && stage == "write") { cancellation.Cancel(); }
            return id;
        }, SqlFunctionVolatility.Volatile));
        await using var engine = await builder.BuildAsync(CancellationToken.None);
        var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await SqlDmlSourceMemoryFixture.SeedAsync(session, 3);
        string value = stage == "unique" ? "CASE WHEN k=2 THEN 11 ELSE k+100 END" : "k+100";
        string sql = $"INSERT INTO target SELECT source_probe(k),{value} FROM s RETURNING returning_probe(id)";
        SqlStatementMetrics? observed = null;
        SqlStatementMetrics.AfterMemoryReservation = (metrics, bytes) =>
        {
            if (stage == "handoff" && bytes == 272 && ++admissions == 3) { cancellation.Cancel(); }
            if (observed is not null) { return; }
            observed = metrics;
            metrics.ReservePlainSelectMemory(priorReservation, grant);
        };

        // Act
        try
        {
            if (stage == "unique")
            {
                var error = await Should.ThrowAsync<SqlConstraintViolationException>(async () => await session.ExecuteAsync(sql, cancellationToken: cancellation.Token));
                error.ConstraintKind.ShouldBe("UNIQUE");
            }
            else
            {
                await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(sql, cancellationToken: cancellation.Token));
            }
        }
        finally
        {
            SqlStatementMetrics.AfterMemoryReservation = null;
        }

        // Assert
        observed.ShouldBeSameAs(session.LastStatementMetrics.ShouldNotBeNull());
        observed!.PlainSelectMemoryBytes.ShouldBe(priorReservation);
        observed.HashMemoryBytes.ShouldBe(priorReservation);
        observed.ReleasePlainSelectMemory(priorReservation);
        sourceCalls.ShouldBe(stage == "source" ? 2 : 3);
        if (stage == "handoff") { admissions.ShouldBe(3); }
        returningCalls.ShouldBe(stage is "write" or "unique" ? 1 : 0);
        await SqlDmlSourceMemoryFixture.VerifyTransactionAsync(session, database);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DML source: individual buffers admit before retention and reject a skipped reservation (#1828)")]
    [InlineData("collector", "DELETE FROM dst WHERE id IN (SELECT k FROM src ORDER BY k)")]
    [InlineData("ProjectAndSortRows.outputBytes", "DELETE FROM dst WHERE EXISTS (SELECT k FROM src)")]
    [InlineData("Deduplicate.seenBytes", "UPDATE dst SET id=0 WHERE id IN (SELECT DISTINCT k FROM src)")]
    [InlineData("ExecuteMaterializedPlainGroupAsync.input", "DELETE FROM dst WHERE EXISTS (SELECT COUNT(*) FROM src GROUP BY k)")]
    [InlineData("ExecuteMaterializedPlainGroupAsync.keyBytes", "DELETE FROM dst WHERE EXISTS (SELECT COUNT(*) FROM src GROUP BY k)")]
    [InlineData("ExecuteMaterializedPlainGroupAsync.retainedBytes", "DELETE FROM dst WHERE EXISTS (SELECT COUNT(*) FROM src GROUP BY k)")]
    [InlineData("RetainNestedLoopInner.memory", "DELETE FROM dst WHERE id IN (SELECT a.k FROM src a CROSS JOIN src b WHERE a.k<b.k)")]
    [InlineData("RetainNestedLoopInner.memory", "DELETE FROM dst WHERE EXISTS (SELECT a.k FROM src a CROSS JOIN src b WHERE a.k<b.k)")]
    [InlineData("ExecuteJoinAsync.matchBytes", "DELETE FROM dst WHERE EXISTS (SELECT a.k FROM src a JOIN src b ON a.k=b.k)")]
    // IN consumes the full input. EXISTS can use a cursor without reserving this buffer.
    [InlineData("EnumerateNormalizedJoinRowsAsync.buffer.Memory", "DELETE FROM dst WHERE id IN (SELECT a.k FROM src a FULL JOIN dst b ON a.k=b.id)")]
    [InlineData("ProjectAndSortRows.sourceBytes", "DELETE FROM dst WHERE id IN (SELECT observe_value(k) FROM src ORDER BY k)")]
    [InlineData("SortRows.keyBytes", "DELETE FROM dst WHERE id IN (SELECT observe_value(k) FROM src ORDER BY k)")]
    [InlineData("SortRows.sortedBytes", "DELETE FROM dst WHERE id IN (SELECT observe_value(k) FROM src ORDER BY k)")]
    [InlineData("ProjectAndSortRows.sortedBytes", "DELETE FROM dst WHERE id IN (SELECT observe_value(k) FROM src ORDER BY k)")]
    [InlineData("ProjectAndSortRows.selected", "INSERT INTO dst SELECT nextval('n') FROM src ORDER BY k")]
    [InlineData("ExecuteMaterializedPlainGroupAsync.ordered", "DELETE FROM dst WHERE EXISTS (SELECT STRING_AGG(CAST(k AS TEXT),',' ORDER BY k) FROM src)")]
    [InlineData("aggregate-distinct", "DELETE FROM dst WHERE EXISTS (SELECT COUNT(DISTINCT k) FROM src)")]
    [InlineData("aggregate-ordered", "DELETE FROM dst WHERE EXISTS (SELECT STRING_AGG(CAST(k AS TEXT),',' ORDER BY k) FROM src)")]
    [InlineData("aggregate-extremum", "DELETE FROM dst WHERE EXISTS (SELECT MIN(RPAD(CAST(k AS TEXT),256,'x')) FROM src)")]
    [InlineData("aggregate-string", "DELETE FROM dst WHERE EXISTS (SELECT STRING_AGG(CAST(k AS TEXT),',') FROM src)")]
    [InlineData("ExecutePipelinedGroupAsync.keyBytes", "INSERT INTO dst SELECT COUNT(*) OVER() FROM (SELECT COUNT(*) AS c FROM src GROUP BY k) g")]
    [InlineData("MaterializeSetOperandBaseAsync.result", "DELETE FROM dst WHERE id IN (SELECT k FROM src UNION SELECT id FROM dst)")]
    [InlineData("MaterializeSetOperandBaseAsync.retainedBytes", "DELETE FROM dst WHERE id IN (SELECT k FROM src UNION SELECT id FROM dst)")]
    [InlineData("MaterializeSetOperandBaseAsync.seenBytes", "DELETE FROM dst WHERE id IN (SELECT k FROM src UNION SELECT id FROM dst)")]
    [InlineData("ExecuteSetOperationAsync.seenBytes", "DELETE FROM dst WHERE id IN (SELECT k FROM src UNION SELECT id FROM dst)")]
    [InlineData("ExecuteSetOperationAsync.retainedBytes", "DELETE FROM dst WHERE id IN (SELECT k FROM src UNION SELECT id FROM dst)")]
    [InlineData("ExecuteSetOperationAsync.countsBytes", "DELETE FROM dst WHERE id IN (SELECT k FROM src INTERSECT SELECT id FROM dst)")]
    [InlineData("ExecuteSetOperationAsync.countsBytes", "DELETE FROM dst WHERE id IN (SELECT k FROM src EXCEPT SELECT id FROM dst)")]
    [InlineData("TryAdmitSetLeft.left", "DELETE FROM dst WHERE id IN (SELECT k FROM src INTERSECT SELECT id FROM dst)")]
    [InlineData("ExecuteSetOperationAsync.right", "DELETE FROM dst WHERE id IN (SELECT k FROM src EXCEPT SELECT id FROM dst)")]
    [InlineData("MaterializeRelationAsync.retainedBytes", "WITH c AS (SELECT k FROM src) DELETE FROM dst WHERE EXISTS (SELECT k FROM c)")]
    [InlineData("MaterializeRelationAsync.result", "WITH c AS (SELECT k FROM src) DELETE FROM dst WHERE EXISTS (SELECT k FROM c)")]
    [InlineData("AdmitMembershipInput.result", "UPDATE dst SET id=0 WHERE id=(SELECT k FROM src WHERE k=dst.id)")]
    [InlineData("AppendMembership.retained", "UPDATE dst SET id=42 WHERE id<ALL (SELECT k FROM src)")]
    [InlineData("AdmitMembershipCopy.copy", "UPDATE dst SET id=42 WHERE id<ALL (SELECT k FROM src)")]
    [InlineData("frame", "DELETE FROM dst WHERE id IN (SELECT k FROM src) AND id<=ALL (SELECT k FROM src)")]
    [InlineData("collector", "INSERT INTO dst SELECT k FROM src WHERE NOT EXISTS (SELECT 1 FROM dst WHERE id=0) ORDER BY k,k+1,k+2")]
    [InlineData("frame", "INSERT INTO dst SELECT k FROM src WHERE NOT EXISTS (SELECT 1 FROM dst WHERE id=0) AND k IN (SELECT k FROM src) AND k<=ALL (SELECT k+4 FROM src)")]
    public async Task ExecuteAsync_RetainedBuffer_ShouldRejectSkippedReservation(string site, string sql)
    {
        // Arrange: measure the natural statement peak, then execute on both sides of its own grant.
        // A group input that takes much of a small grant leaves it row by row, so the peak that
        // counts is the one under the statement's own grant.
        long peak = await RunAsync(1048576, pressure: false, skip: false, expectRefusal: false);
        peak.ShouldBeGreaterThan(1);
        peak = await RunAsync(peak, pressure: false, skip: false, expectRefusal: false);
        await RunAsync(peak - 1, pressure: false, skip: false, expectRefusal: true);
        if (site == "RetainNestedLoopInner.memory" && sql.Contains("EXISTS", StringComparison.Ordinal))
        {
            // EXISTS stops at the first match, so its loop can read the inner rows again when it
            // finds no room to keep them. IN above needs the room.
            await RunAsync(peak, pressure: true, skip: false, expectRefusal: false);
            await RunAsync(peak, pressure: true, skip: true, expectRefusal: false);
            return;
        }

        // These two hooks select an owner at construction, before its first reservation.
        // A second membership child overlaps the first cached vector for the frame case.
        if (site is "frame" or "collector")
        {
            long skipped = await RunAsync(peak - 1, pressure: false, skip: true, expectRefusal: false);
            skipped.ShouldBeLessThan(peak);
            _output.WriteLine($"DML_BUFFER|{site}|{sql}|fit={peak}|skip={skipped}");
            return;
        }

        // Act / Assert: a buffer reached before the global peak can be missing without
        // moving that peak. Consume the remaining grant immediately before its first
        // admission. Both runs present the identical headroom and select only this owner.
        await RunAsync(peak, pressure: true, skip: false, expectRefusal: true);
        await RunAsync(peak, pressure: true, skip: true, expectRefusal: false);
        _output.WriteLine($"DML_BUFFER|{site}|{sql}|fit={peak}");

        async Task<long> RunAsync(long grant, bool pressure, bool skip, bool expectRefusal)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("dml-bound");
            builder.Options.StatementMemoryBudget = grant;
            builder.Functions.Add(SqlScalarFunction.Create("observe_value", (int k) => k, SqlFunctionVolatility.Volatile));
            await using var engine = await builder.BuildAsync(CancellationToken.None);
            TestObjects.SqlExecutionBudget.UseDefaultParseLimit(engine);
            var database = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            database.Catalog.ForceValueSortForTest = true;
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            foreach (string setup in new[] { "CREATE SEQUENCE n", "CREATE TABLE src(k INT)", "CREATE TABLE dst(id INT)", "INSERT INTO src VALUES(1),(2),(3),(4)", "INSERT INTO dst VALUES(1)" })
            {
                await session.ExecuteAsync(setup, cancellationToken: CancellationToken.None);
            }
            database.Catalog.ForceRowWindowsForTest = true;
            var observed = new HashSet<string>();
            SqlStatementMetrics? charged = null;
            long held = 0;
            bool passedAdmission = false;
            try
            {
                if (pressure || skip)
                {
                    SqlPlanExecutor.SkipDmlSourceReservation = (candidate, metrics) =>
                    {
                        observed.Add(candidate);
                        if (!pressure) { return candidate == site; }
                        if (charged is not null)
                        {
                            // Reaching the following buffer proves the previous admission completed.
                            passedAdmission = true;
                            metrics.ReleasePlainSelectMemory(held);
                            held = 0;
                            return skip && candidate == site;
                        }
                        if (candidate != site) { return false; }
                        charged = metrics;
                        held = grant - metrics.HashMemoryBytes;
                        metrics.ReservePlainSelectMemory(held, grant);
                        return skip;
                    };
                }
                if (expectRefusal)
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05067");
                    if (pressure) { passedAdmission.ShouldBeFalse(); }
                }
                else
                {
                    var result = await session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);
                    result.Status.ShouldBe(DatabaseResultStatus.Success);
                }
            }
            finally
            {
                SqlPlanExecutor.SkipDmlSourceReservation = null;
                charged?.ReleasePlainSelectMemory(held);
                if (pressure || skip) { observed.ShouldContain(site, string.Join(", ", observed)); }
            }
            var metrics = session.LastStatementMetrics.ShouldNotBeNull();
            metrics.PlainSelectMemoryBytes.ShouldBe(0, $"grant={grant}, pressure={pressure}, skip={skip}");
            metrics.HashMemoryBytes.ShouldBe(0, $"grant={grant}, pressure={pressure}, skip={skip}");
            metrics.PeakHashMemoryBytes.ShouldBeLessThanOrEqualTo(grant);
            return metrics.PeakHashMemoryBytes;
        }
    }
}
