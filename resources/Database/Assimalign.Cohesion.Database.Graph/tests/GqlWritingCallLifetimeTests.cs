using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GqlWritingCallLifetimeTests
{
    private readonly ITestOutputHelper _output;

    public GqlWritingCallLifetimeTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - a gated failure or cancellation in a later invocation rolls back every write (#1807)")]
    [InlineData("read", false, false)]
    [InlineData("read", true, true)]
    [InlineData("write", false, true)]
    [InlineData("write", true, false)]
    [InlineData("return", false, false)]
    [InlineData("return", true, true)]
    public async Task Execute_GatedLaterInvocation_ShouldRestoreGraphAndIndexesAsync(string phase, bool cancel, bool explicitTransaction)
    {
        // Arrange
        var token = CancellationToken.None;
        using var cancellation = new CancellationTokenSource();
        int gated = 0;
        var builder = GraphDatabaseEngine.CreateBuilder("call-atomic");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("call_gate", value =>
        {
            if (value != 2) { return value; }
            gated++;
            if (cancel) { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
            throw new InvalidOperationException();
        }));
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("INSERT (:P {k:0,v:0})-[:R {v:0}]->(:P {k:3,v:0}), (:Doomed {k:1})-[:R {v:1}]->(:Keep)", cancellationToken: token);
        await GraphStatements.RunAsync(session, "CREATE INDEX by_key FOR (n:P) ON (n.k)", token);
        await GraphStatements.RunAsync(session, "CREATE INDEX by_deleted_key FOR (n:Doomed) ON (n.k)", token);
        string[] before = await GraphCallOracle.CaptureAsync(database, session, token);
        await using var transaction = explicitTransaction ? await session.BeginTransactionAsync(token) : null;
        if (transaction is not null) { await session.ExecuteAsync("INSERT (:Earlier)", cancellationToken: token); }
        string predicate = phase == "read" ? "FILTER call_gate(x)>0 " : "";
        string property = phase == "write" ? "call_gate(x)" : "x";
        string projection = phase == "return" ? "call_gate(x)" : "x";
        string statement = $"FOR x IN [1,2] CALL (x) {{ {predicate}MATCH (d:Doomed {{k:x}}) DETACH DELETE d NEXT MATCH (n:P {{k:0}}) SET n.v=x " +
            $"INSERT (n)-[:R {{v:x}}]->(:P {{k:{property}}}) RETURN {projection} AS y }} RETURN y";

        // Act
        if (cancel)
        {
            var error = await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync(statement, cancellationToken: cancellation.Token));
            error.CancellationToken.ShouldBe(cancellation.Token);
        }
        else
        {
            await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(statement, cancellationToken: token));
        }

        // Assert
        gated.ShouldBe(1);
        session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
        session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
        if (transaction is not null)
        {
            transaction.State.ShouldBe(TransactionState.Faulted);
            var fault = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("RETURN 1", cancellationToken: token));
            fault.Diagnostics.Single().Code.ShouldBe("CG04007");
            await transaction.RollbackAsync(token);
        }
        (await GraphCallOracle.CaptureAsync(database, session, token)).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - cancellation in a later MERGE freshness probe undoes earlier invocations (#1807)")]
    public async Task Execute_CanceledMergeRecheck_ShouldRestoreGraphAndReleaseLocksAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        using var canceled = new CancellationTokenSource();
        int invocation = 0, probes = 0;
        var builder = GraphDatabaseEngine.CreateBuilder("call-merge-cancel");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("start_probe", x => { invocation++; return x; }));
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("INSERT (:P {k:0,v:0})", cancellationToken: token);
        await GraphStatements.RunAsync(session, "CREATE INDEX by_key_copy FOR (n:P) ON (n.v)", token);
        var before = await GraphCallOracle.CaptureAsync(database, session, token);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        // P has one committed label posting. The second visit in invocation two is the
        // fresh-view probe of the same MERGE decision.
        database.Store.OnLabelEntryRead = () => { if (invocation == 2 && ++probes == 2) { canceled.Cancel(); } };
        // Act
        try
        {
            var error = await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(
                "FOR x IN [1,0] CALL (x) { LET key=start_probe(x) INSERT (:Temporary) MERGE (:P {k:key}) }",
                cancellationToken: canceled.Token));
            error.CancellationToken.ShouldBe(canceled.Token);
        }
        finally { database.Store.OnLabelEntryRead = null; }
        // Assert
        invocation.ShouldBe(2);
        probes.ShouldBe(2);
        transaction.State.ShouldBe(TransactionState.Faulted);
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        await transaction.RollbackAsync(token);
        (await GraphCallOracle.CaptureAsync(database, session, token)).ShouldBe(before);
        (await session.ExecuteAsync("CALL () { MERGE (:P {k:1}) }", cancellationToken: token)).AffectedCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - overlapping writing units serialize before reading the outer match (#1807)")]
    public async Task Execute_ConcurrentSetCalls_ShouldMaterializeAfterAcquiringWriterAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var values = new List<long>();
        var builder = GraphDatabaseEngine.CreateBuilder("call-writer");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("read_version", value => { values.Add(value); return value; }));
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await first.ExecuteAsync("INSERT (:P {v:0})", cancellationToken: token);
        string statement = "MATCH (n:P) LET current=read_version(n.v) CALL (n,current) { SET n.v=current+1 }";
        await using var winner = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await using var loser = await second.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        (await first.ExecuteAsync(statement, cancellationToken: token)).AffectedCount.ShouldBe(1);

        // Act
        var pending = second.ExecuteAsync(statement, cancellationToken: token).AsTask();
        pending.IsCompleted.ShouldBeFalse();
        values.ShouldBe(new long[] { 0 });
        await winner.CommitAsync(token);
        (await pending).AffectedCount.ShouldBe(1);
        await loser.CommitAsync(token);

        // Assert
        values.ShouldBe(new long[] { 0, 1 });
        (await GraphCallOracle.ExecuteAsync(first, "MATCH (n:P) RETURN n.v", token)).Rows.ShouldBe(new[] { "2" });
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - writing units release materialized stages between invocations and share work grants (#1807)")]
    public async Task Execute_RepeatedUnits_ShouldBoundPeakAndShareWorkLimitAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-budget-lifetime", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        string source = "FOR x IN $inputs CALL () { FOR y IN $ys FILTER FALSE INSERT (:Never) } RETURN x";
        var parameters = new Dictionary<string, object?> { ["inputs"] = new[] { 1 }, ["ys"] = Enumerable.Range(0, 256).ToArray() };
        // Act
        await session.ExecuteAsync(source, parameters, token);
        long single = session.LastStatementMetrics!.Memory.PeakRetainedBytes;
        parameters["inputs"] = Enumerable.Range(0, 16).ToArray();
        await session.ExecuteAsync(source, parameters, token);
        var repeated = session.LastStatementMetrics.Memory;
        // Assert
        repeated.PeakRetainedBytes.ShouldBeLessThan(single * 2);
        repeated.RetainedBytes.ShouldBe(0);
        repeated.ActiveLeases.ShouldBe(0);
        var limited = GraphQueryRequest.FromGql(source, parameters, new() { WorkUnits = 300 });
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(limited, token));
        refusal.Diagnostics.Single(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code.ShouldBe("CG05004");
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
        session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - nested MERGE writer waits before evaluating any input and retains #1735 isolation (#1807)")]
    [InlineData(IsolationLevel.Snapshot)]
    [InlineData(IsolationLevel.ReadCommitted)]
    public async Task Execute_ContendingMergeCalls_ShouldSerializeOrAbortStaleDecisionAsync(IsolationLevel isolation)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var entered = new List<long>();
        var returned = new List<long>();
        var builder = GraphDatabaseEngine.CreateBuilder("call-race");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("call_probe", x => { entered.Add(x); return x; }));
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("call_return", x => { returned.Add(x); return x; }));
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        // Establish the index and the token before either writer pins its snapshot.
        await first.ExecuteAsync("INSERT (:P {k:0})", cancellationToken: token);
        await GraphStatements.RunAsync(first, "CREATE INDEX by_key FOR (n:P) ON (n.k)", token);
        await using var winner = await first.BeginTransactionAsync(isolation, token);
        await using var loser = await second.BeginTransactionAsync(isolation, token);
        var write = await first.ExecuteAsync("CALL () { MERGE (:P {k:2}) }", cancellationToken: token);
        write.AffectedCount.ShouldBe(1);

        // Act: after the grant, the first loser invocation creates key 1. Its second decision
        // must see key 2 under ReadCommitted or abort the whole transaction under Snapshot.
        var pending = second.ExecuteAsync("FOR x IN [1,2] LET k=call_probe(x) CALL (k) { MERGE (:P {k:k}) RETURN call_return(k) AS done } RETURN done", cancellationToken: token).AsTask();
        pending.IsCompleted.ShouldBeFalse();
        entered.ShouldBeEmpty();
        database.Coordinator.LockManager.TryAcquire(loser.Context.Sequence, LockResource.Database(), LockMode.Exclusive).ShouldBeFalse();
        await winner.CommitAsync(token);

        // Assert
        if (isolation == IsolationLevel.Snapshot)
        {
            var error = await Should.ThrowAsync<DatabaseTransactionAbortedException>(pending);
            error.Diagnostics.Single().Code.ShouldBe("CG04024");
            loser.State.ShouldBe(TransactionState.Faulted);
            await loser.RollbackAsync(token);
        }
        else
        {
            (await pending).AffectedCount.ShouldBe(1);
            await loser.CommitAsync(token);
        }
        entered.ShouldBe(new long[] { 1, 2 });
        returned.ShouldBe(isolation == IsolationLevel.Snapshot ? new long[] { 1 } : new long[] { 1, 2 });
        (await GraphCallOracle.ExecuteAsync(first, "MATCH (n:P) RETURN n.k ORDER BY n.k", token)).Rows
            .ShouldBe(isolation == IsolationLevel.Snapshot ? new[] { "0", "2" } : new[] { "0", "1", "2" });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - shared scalar CALL imports walk their elements once for refresh and retention (#1807)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_SharedScalarImport_ShouldBoundElementVisitsAndDetectUncachedWalkAsync(bool nested)
    {
        // Arrange
        const int count = 64;
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-shared-input", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, count).Select(i => (long)i).ToArray() };
        string source = nested
            ? "LET xs={items:[$xs]} FOR x IN xs.items[0] CALL (*) { INSERT (:W {k:x}) } RETURN count(x)"
            : "LET xs=$xs FOR x IN xs CALL (*) { INSERT (:W {k:x}) } RETURN count(x)";
        foreach (bool skipCache in new[] { false, true })
        {
            int refresh = 0, retained = 0, lookups = 0;
            GraphQueryMemory.CallContainerTestHook = (value, action) =>
            {
                if (value is IList { Count: count } list && list[0] is long)
                {
                    if (action == "retain") { retained++; }
                    if (action == "refresh") { refresh++; }
                }
                if (action == "cache") { lookups++; return !skipCache; }
                return true;
            };
            try
            {
                // Act
                await using var transaction = await session.BeginTransactionAsync(token);
                var result = await session.ExecuteAsync(source, parameters, token);
                await transaction.RollbackAsync(token);

                // Assert
                result.AffectedCount.ShouldBe(count);
                lookups.ShouldBeGreaterThan(0);
                retained.ShouldBe(count);
                if (skipCache) { refresh.ShouldBeGreaterThanOrEqualTo(count * count); }
                else { refresh.ShouldBe(count); }
                session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
                _output.WriteLine($"nested={nested} skipCache={skipCache} refresh={refresh} retained={retained} lookups={lookups}");
            }
            finally { GraphQueryMemory.CallContainerTestHook = null; }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - a canceled walk of a graph-containing import rolls back earlier invocations (#1807)")]
    public async Task Execute_CanceledContainerWalk_ShouldReleaseGrantsAndUndoFirstWriteAsync()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        int writes = 0, visits = 0;
        var builder = GraphDatabaseEngine.CreateBuilder("call-container-cancel");
        builder.Functions.Add(GraphScalarFunction.Create<long, long>("mark_write", x => { writes++; return x; }));
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("INSERT (:P)", cancellationToken: token);
        var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, 1024).ToArray() };
        GraphQueryMemory.CallContainerTestHook = (value, action) =>
        {
            if (writes == 1 && action == "refresh" && value is IList { Count: 1024 } list && list[0] is IList &&
                ++visits == 512) { cancellation.Cancel(); }
            return true;
        };
        try
        {
            // Act
            var error = await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(
                "MATCH (n:P) LET xs=[i IN $xs | [n,i]] FOR x IN [1,2] CALL (xs,x) { INSERT (:W {k:mark_write(x)}) }",
                parameters, token));

            // Assert
            error.CancellationToken.ShouldBe(token);
            visits.ShouldBe(512);
            writes.ShouldBe(1);
            session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
            session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
        }
        finally { GraphQueryMemory.CallContainerTestHook = null; }
        (await GraphCallOracle.ExecuteAsync(session, "MATCH (n:W) RETURN count(n)", CancellationToken.None)).Rows.ShouldBe(new[] { "0" });
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - a skipped invocation reservation defeats the same measured memory limit (#1807)")]
    [InlineData("bindings")]
    [InlineData("effects")]
    [InlineData("aliases")]
    public async Task Execute_WritingCallReservations_ShouldBoundPeakAndDetectSkippedChargeAsync(string buffer)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("call-budget", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        string values = string.Join(",", Enumerable.Range(0, 64));
        await session.ExecuteAsync($"FOR k IN [{values}] INSERT (:P {{k:k}})", cancellationToken: token);
        string source = buffer switch
        {
            "bindings" => $"CALL () {{ FOR x IN [{values}] FOR y IN [1,2,3] FILTER FALSE INSERT (:Never) }}",
            "aliases" => "MATCH (n:P {k:0}) LET xs=[i IN $input | [n,i]] CALL (xs) { INSERT (:P {k:1}) }",
            _ => "CALL () { MATCH (n:P) SET n.v=1 }",
        };
        var parameters = buffer == "aliases" ? new Dictionary<string, object?>
        {
            // Each inner list contains a graph alias that must be resolved on this visit.
            ["input"] = Enumerable.Range(0, 1024).Select(i => (long)i).ToArray(),
        } : null;
        int probes = 0;
        bool skip = false;
        GraphPlanExecutor.CallReservationTestHook = name =>
        {
            if (name != buffer) { return true; }
            probes++;
            return !skip;
        };

        // Act / Assert: use separate rollback transactions so every run changes the same entities.
        try
        {
            await using (var normal = await session.BeginTransactionAsync(token))
            {
                await session.ExecuteAsync(source, parameters, token);
                await normal.RollbackAsync(token);
            }
            probes.ShouldBeGreaterThan(0);
            long peak = session.LastStatementMetrics!.Memory.PeakRetainedBytes;
            peak.ShouldBeInRange(1000L, 2L * 1024 * 1024);
            _output.WriteLine($"{buffer} charged peak={peak} probes={probes} limit={peak - 1}");
            var bounded = GraphQueryRequest.FromGql(source, parameters, new() { MemoryBytes = peak - 1 });
            probes = 0;
            await using (var limited = await session.BeginTransactionAsync(token))
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(bounded, token));
                error.Diagnostics.Single(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Code.ShouldBe("CG05020");
                probes.ShouldBeGreaterThan(0);
                session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
                session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
                await limited.RollbackAsync(token);
            }

            probes = 0;
            skip = true;
            await using var mutant = await session.BeginTransactionAsync(token);
            await session.ExecuteAsync(bounded, token);
            probes.ShouldBeGreaterThan(0);
            session.LastStatementMetrics.Memory.PeakRetainedBytes.ShouldBeLessThan(peak);
            _output.WriteLine($"{buffer} skipped peak={session.LastStatementMetrics.Memory.PeakRetainedBytes} probes={probes}");
            session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
            session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
            await mutant.RollbackAsync(token);
        }
        finally { GraphPlanExecutor.CallReservationTestHook = null; }
    }
}
