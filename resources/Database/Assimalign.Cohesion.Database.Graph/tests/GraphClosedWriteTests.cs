using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphClosedWriteTests
{
    private readonly ITestOutputHelper _output;

    public GraphClosedWriteTests(ITestOutputHelper output) { _output = output; }

    public static IEnumerable<object[]> WriteMatrix()
    {
        foreach (var (write, twin, rule) in GraphClosedWriteCases.Cases())
        {
            foreach (string scope in new[] { "autocommit", "transaction", "after rollback to savepoint" })
            {
                yield return [write, twin, rule, scope, false];
                if (!write.StartsWith("typed ", StringComparison.Ordinal)) { yield return [write, twin, rule, scope, true]; }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Closed writes refuse uncovered elements and discovery at each write stage")]
    [MemberData(nameof(WriteMatrix))]
    public async Task Execute_ClosedWritePath_ShouldRefuseAndPreserveCatalogAsync(string write, string twin, string rule, string scope, bool call)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-writes", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        foreach (var (mode, conforming) in new[] { ("untyped", false), ("untyped", true), ("open", false), ("open", true), ("closed", false) })
        {
            var database = await engine.CreateDatabaseAsync(conforming ? mode + "_twin" : mode, token);
            await using var session = await database.CreateSessionAsync(token);
            if (mode != "untyped") { await session.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token); }
            await session.ExecuteAsync("CREATE LABEL Old", cancellationToken: token);
            await session.ExecuteAsync("CREATE RELATIONSHIP TYPE OLD", cancellationToken: token);
            var single = await database.CreateNodeAsync(session, ["A"], new Dictionary<string, object?> { ["p"] = 9L }, token);
            await session.ExecuteAsync("INSERT (:A:B:I {p:7,q:8}), (n:A {p:6})-[:R {p:5}]->(n)", cancellationToken: token);
            if (mode == "closed") { await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token); }

            // Act
            await using var snapshot = await BeginAsync();
            const string countNodes = "MATCH (n) RETURN count(n)";
            await GraphStatements.RowsAsync(session, countNodes);
            long baselineWork = session.LastStatementMetrics!.Consumed;
            int before = CatalogRecords(database);
            if (mode == "closed")
            {
                var removed = database.DataStorage.CatalogVersionDeleted;
                int revertedRecords = 0;
                database.DataStorage.CatalogVersionDeleted = (page, slot, bytes) =>
                {
                    revertedRecords++;
                    removed?.Invoke(page, slot, bytes);
                };
                DatabaseException error;
                try
                {
                    error = await Should.ThrowAsync<DatabaseException>(async () => await WriteAsync(write));
                    if (snapshot is not null) { await snapshot.RollbackAsync(token); }
                }
                finally { database.DataStorage.CatalogVersionDeleted = removed; }

                // Assert
                revertedRecords.ShouldBe(0);
                error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03014");
                error.Message.ShouldContain(rule, Case.Sensitive);
                var metrics = session.LastStatementMetrics!;
                metrics.Memory.ActiveLeases.ShouldBe(0);
                metrics.Memory.RetainedBytes.ShouldBe(0);
                CatalogRecords(database).ShouldBe(before);
                (await GraphStatements.RowsAsync(session, countNodes)).ShouldHaveSingleItem()[0].ShouldBe(3L);
                session.LastStatementMetrics!.Consumed.ShouldBe(baselineWork);
                (await GraphStatements.RowsAsync(session, "MATCH ()-[r]->() RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
                await using var valid = await BeginAsync();
                await WriteAsync(twin);
                if (valid is not null) { await valid.CommitAsync(token); }
                CatalogRecords(database).ShouldBe(before);
            }
            else
            {
                await WriteAsync(conforming ? twin : write);
                if (snapshot is not null) { await snapshot.CommitAsync(token); }
            }

            async Task<GraphDatabaseTransaction?> BeginAsync()
            {
                if (scope == "autocommit") { return null; }
                var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, token);
                if (scope == "after rollback to savepoint")
                {
                    await session.ExecuteAsync("SAVEPOINT marker", cancellationToken: token);
                    await session.ExecuteAsync("INSERT (:U)", cancellationToken: token);
                    await session.ExecuteAsync("ROLLBACK TO marker", cancellationToken: token);
                }
                return transaction;
            }

            async Task WriteAsync(string statement)
            {
                if (statement.StartsWith("typed node", StringComparison.Ordinal))
                {
                    string[] labels = statement switch
                    {
                        "typed node without labels" => [],
                        "typed node Old" => ["A", "Old"],
                        "typed node Fresh" => ["Fresh"],
                        _ => ["A"],
                    };
                    string key = statement switch { "typed node q" => "q", "typed node fresh key" => "fresh", _ => "p" };
                    await database.CreateNodeAsync(session, labels, new Dictionary<string, object?> { [key] = 2L }, token);
                }
                else if (statement.StartsWith("typed edge", StringComparison.Ordinal))
                {
                    string type = statement switch { "typed edge OLD" => "OLD", "typed edge FRESH" => "FRESH", _ => "R" };
                    string key = statement switch { "typed edge q" => "q", "typed edge fresh key" => "fresh", _ => "p" };
                    await database.CreateRelationshipAsync(session, single.Id, single.Id, type, new Dictionary<string, object?> { [key] = 2L }, token);
                }
                else { await session.ExecuteAsync(call ? "CALL () { " + statement + " }" : statement, cancellationToken: token); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Delete, detach, optional removals and completed MERGE stay available under a closed type")]
    [InlineData("MATCH (n:A) REMOVE n.p")]
    [InlineData("MATCH (n:A) REMOVE n:Absent")]
    [InlineData("MATCH ()-[r:R]->() REMOVE r.p")]
    [InlineData("MATCH ()-[r:R]->() DELETE r")]
    [InlineData("MATCH (n:A) DETACH DELETE n")]
    [InlineData("MERGE (n:I {q:2}) ON CREATE SET n:B")]
    [InlineData("MERGE (n {q:2}) ON CREATE SET n:B:I")]
    [InlineData("MERGE (:A)-[r:R {q:2}]->(:A) ON CREATE SET r={p:2}")]
    [InlineData("MERGE (n:A {p:1}) RETURN n.p")]
    public async Task Execute_ConformingStage_ShouldPreserveCatalogAsync(string query)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-stage", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
        await session.ExecuteAsync("INSERT (a:A {p:1})-[:R {p:1}]->(a)", cancellationToken: token);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token);
        int before = CatalogRecords(database);

        // Act
        var result = await session.ExecuteAsync(query, cancellationToken: token);
        if (result is DatabaseResultSet rows)
        {
            await using (rows) { await foreach (var row in rows.GetRowsAsync(token)) { row.GetValue(0).ShouldBe(1L); } }
        }

        // Assert
        CatalogRecords(database).ShouldBe(before);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Deletes preserve closed membership in every transaction context")]
    [InlineData("autocommit")]
    [InlineData("transaction")]
    [InlineData("after rollback to savepoint")]
    public async Task Delete_ClosedElements_ShouldAdmitTypedAndTextDeletesAsync(string scope)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-deletes", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token);
        var node = await database.CreateNodeAsync(session, ["A"], cancellationToken: token);
        var edge = await database.CreateRelationshipAsync(session, node.Id, node.Id, "R", cancellationToken: token);
        await session.ExecuteAsync("INSERT (a:A)-[:R]->(a), (b:B:I)", cancellationToken: token);
        int before = CatalogRecords(database);
        await using var transaction = scope == "autocommit" ? null : await session.BeginTransactionAsync(token);
        if (scope == "after rollback to savepoint")
        {
            await session.ExecuteAsync("SAVEPOINT marker", cancellationToken: token);
            await session.ExecuteAsync("MATCH (n) DETACH DELETE n", cancellationToken: token);
            await session.ExecuteAsync("ROLLBACK TO marker", cancellationToken: token);
        }

        // Act
        (await database.DeleteRelationshipAsync(session, edge.Id, token)).ShouldBeTrue();
        (await database.DeleteNodeAsync(session, node.Id, token)).ShouldBeTrue();
        await session.ExecuteAsync("CALL () { MATCH (n:A) DETACH DELETE n }", cancellationToken: token);
        await session.ExecuteAsync("MATCH (n:B) DELETE n", cancellationToken: token);
        if (transaction is not null) { await transaction.CommitAsync(token); }

        // Assert
        CatalogRecords(database).ShouldBe(before);
        (await GraphStatements.RowsAsync(session, "MATCH (n) RETURN count(n)")).ShouldHaveSingleItem()[0].ShouldBe(0L);
        (await GraphStatements.RowsAsync(session, "MATCH ()-[r]->() RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(0L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Snapshot deletes across close and closed edits commit with the same work as OPEN")]
    [InlineData("typed node")]
    [InlineData("typed relationship")]
    [InlineData("MATCH (n:B) DELETE n")]
    [InlineData("MATCH ()-[r:R]->() DELETE r")]
    [InlineData("MATCH (n:A) DETACH DELETE n")]
    public async Task Delete_SnapshotAcrossGraphTypeChange_ShouldCommitWithOpenWorkAsync(string path)
    {
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("delete-snapshots", new());
        var open = await DeleteAsync("open");
        _output.WriteLine($"{path}: {open.Work ?? 0} work units, {open.PeakBytes ?? 0} peak grant bytes, {open.CatalogReads} catalog reads");
        foreach (string scenario in new[] { "closed", "close_after_snapshot", "edit_after_snapshot" })
        {
            // A statement is planned twice. The second planning takes the plan of the first, unless the snapshot
            // misses a change of the catalog: it then reads the token of the pattern once more.
            bool readsTwice = scenario != "closed" && open.Work is not null;
            var expected = readsTwice ? open with { CatalogReads = open.CatalogReads + 1 } : open;
            (await DeleteAsync(scenario)).ShouldBe(expected, scenario);
        }

        async Task<(long? Work, long? PeakBytes, int CatalogReads)> DeleteAsync(string scenario)
        {
            // Arrange equivalent data on all four databases and read the node at the writer's snapshot.
            var database = await engine.CreateDatabaseAsync(scenario, token);
            await using var ddl = await database.CreateSessionAsync(token);
            await using var writer = await database.CreateSessionAsync(token);
            await ddl.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
            var node = await database.CreateNodeAsync(ddl, ["A"], cancellationToken: token);
            var edge = await database.CreateRelationshipAsync(ddl, node.Id, node.Id, "R", cancellationToken: token);
            await database.CreateNodeAsync(ddl, ["B", "I"], cancellationToken: token);
            if (scenario is "closed" or "edit_after_snapshot")
            { await ddl.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token); }
            await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.Snapshot, token);
            (await database.GetNodeAsync(writer, node.Id, token)).ShouldNotBeNull();
            if (scenario == "close_after_snapshot")
            { await ddl.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token); }
            if (scenario == "edit_after_snapshot")
            {
                await ddl.ExecuteAsync("ALTER CURRENT GRAPH TYPE ALTER {(:A => {p :: INT64, q :: INT64}), " +
                    "(:A)-[:R => {p :: INT64, q :: INT64}]->(:A)}", cancellationToken: token);
            }

            // Act
            int reads = 0;
            database.Catalog.BeforeRecordRead = () => reads++;
            try
            {
                if (path == "typed node") { (await database.DeleteNodeAsync(writer, node.Id, token)).ShouldBeTrue(); }
                else if (path == "typed relationship") { (await database.DeleteRelationshipAsync(writer, edge.Id, token)).ShouldBeTrue(); }
                else { await writer.ExecuteAsync(path, cancellationToken: token); }
            }
            finally { database.Catalog.BeforeRecordRead = null; }
            var metrics = writer.LastStatementMetrics;
            await transaction.CommitAsync(token);

            // Assert the committed deletion from a different session, including the detached self-loop.
            bool deletesRelationshipOnly = path is "typed relationship" or "MATCH ()-[r:R]->() DELETE r";
            (await GraphStatements.RowsAsync(ddl, "MATCH (n) RETURN count(n)")).ShouldHaveSingleItem()[0]
                .ShouldBe(deletesRelationshipOnly ? 2L : 1L, scenario);
            (await GraphStatements.RowsAsync(ddl, "MATCH ()-[r]->() RETURN count(r)")).ShouldHaveSingleItem()[0]
                .ShouldBe(path == "MATCH (n:B) DELETE n" ? 1L : 0L, scenario);
            return (metrics?.Consumed, metrics?.Memory.PeakRetainedBytes, reads);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Current type mode serializes uncovered writes behind close publication")]
    [InlineData(IsolationLevel.Snapshot, "INSERT (:Fresh)")]
    [InlineData(IsolationLevel.Snapshot, "MATCH (n:A) INSERT (n)-[:FRESH]->(n)")]
    [InlineData(IsolationLevel.Snapshot, "INSERT ({fresh:1})")]
    [InlineData(IsolationLevel.ReadCommitted, "INSERT (:Fresh)")]
    [InlineData(IsolationLevel.ReadCommitted, "MATCH (n:A) INSERT (n)-[:FRESH]->(n)")]
    [InlineData(IsolationLevel.ReadCommitted, "INSERT ({fresh:1})")]
    public async Task Execute_WriterOverlappingClose_ShouldConflictOrRefuseAsync(IsolationLevel isolation, string query)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("closed-race", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var ddl = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        await ddl.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
        await ddl.ExecuteAsync("INSERT (:A)", cancellationToken: token);
        await using var transaction = await writer.BeginTransactionAsync(isolation, token);
        using var published = new ManualResetEventSlim();
        using var writing = new ManualResetEventSlim();
        database.Catalog.AfterGraphTypeMutation = phase =>
        {
            if (phase == "marker")
            {
                published.Set();
                writing.Wait(token);
            }
        };

        // Act
        try
        {
            var close = Task.Run(async () => await ddl.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token), token);
            published.Wait(token);
            var pending = writer.ExecuteAsync(query, cancellationToken: token);
            writing.Set();
            await close;
            var error = await Should.ThrowAsync<DatabaseException>(async () => await pending);

            // Assert
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(isolation == IsolationLevel.Snapshot ? "CG04007" : "CG03014");
            await transaction.RollbackAsync(token);
            (await GraphStatements.RowsAsync(ddl, "MATCH (n) RETURN count(n)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
            (await GraphStatements.RowsAsync(ddl, "MATCH ()-[r]->() RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(0L);
        }
        finally { writing.Set(); database.Catalog.AfterGraphTypeMutation = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Close waits for an earlier writer and validates its committed violation")]
    [InlineData("INSERT (:Fresh)")]
    [InlineData("MATCH (n:A) INSERT (n)-[:FRESH]->(n)")]
    [InlineData("INSERT ({fresh:1})")]
    public async Task Close_WriterHoldingGrant_ShouldRefuseAfterCommitAsync(string query)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("writer-before-close", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var ddl = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        await ddl.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
        await ddl.ExecuteAsync("INSERT (:A)", cancellationToken: token);
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        await writer.ExecuteAsync(query, cancellationToken: token);

        // Act
        var close = ddl.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token);
        close.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(token);
        var error = await Should.ThrowAsync<DatabaseException>(async () => await close);

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        (await GraphStatements.RowsAsync(ddl, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[1].ShouldBe("OPEN");
        await writer.ExecuteAsync(query, cancellationToken: token);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Typed edge creation checks a stale close before endpoint membership")]
    public async Task CreateRelationshipAsync_StaleCloseAndInvalidEndpoint_ShouldConflictAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-stale-edge", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var ddl = await database.CreateSessionAsync(token);
        await using var writer = await database.CreateSessionAsync(token);
        await ddl.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
        var endpoint = await database.CreateNodeAsync(ddl, ["B", "I"], cancellationToken: token);
        await using var transaction = await writer.BeginTransactionAsync(IsolationLevel.Snapshot, token);
        await ddl.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await database.CreateRelationshipAsync(writer, endpoint.Id, endpoint.Id, "R", cancellationToken: token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04007");
        await transaction.RollbackAsync(token);
        error = await Should.ThrowAsync<DatabaseException>(async () =>
            await database.CreateRelationshipAsync(writer, endpoint.Id, endpoint.Id, "R", cancellationToken: token));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closed typed edge writes reserve the selected edge declaration decode")]
    public async Task CreateRelationshipAsync_ClosedWideEdge_ShouldRequireDecodeGrantAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-edge-budget", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        string properties = string.Join(", ", Enumerable.Range(0, 100).Select(i => $"property_{i} :: STRING"));
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Node =>), (:Node)-[:EDGE => {" + properties + "}]->(:Node)}", token);
        var node = await database.CreateNodeAsync(session, ["Node"], cancellationToken: token);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE CLOSED", token);
        engine.EngineOptions.QueryMemoryBudget = 16_384;

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await database.CreateRelationshipAsync(session, node.Id, node.Id, "EDGE", cancellationToken: token));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05020");
        session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
        session.LastStatementMetrics.Memory.ActiveLeases.ShouldBe(0);
        engine.EngineOptions.QueryMemoryBudget = 1_048_576;
        await database.CreateRelationshipAsync(session, node.Id, node.Id, "EDGE", cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Closed typed writes enforce required property keys ordinally")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_ClosedTypedWriteWithCustomComparer_ShouldEnforceStoredKeySpellingAsync(bool edge)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-key-spelling", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => {p :: INT64 NOT NULL, P :: INT64}), " +
            "(:N)-[:R => {p :: INT64 NOT NULL, P :: INT64}]->(:N)}", token);
        var node = await database.CreateNodeAsync(session, ["N"], new Dictionary<string, object?> { ["p"] = 1L }, token);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE CLOSED", token);
        var input = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["P"] = 1L };

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (edge) { await database.CreateRelationshipAsync(session, node.Id, node.Id, "R", input, token); }
            else { await database.CreateNodeAsync(session, ["N"], input, token); }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        error.Message.ShouldContain("'p'", Case.Sensitive);
        session.LastStatementMetrics!.Memory.RetainedBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Closed typed writes encode the same values they validated")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_ClosedTypedInputChangingDuringValidation_ShouldStoreTheValidatedCopyAsync(bool edge)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-input", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(GraphClosedWriteCases.Definition, cancellationToken: token);
        var endpoint = await database.CreateNodeAsync(session, ["A"], cancellationToken: token);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token);
        var labels = new List<string> { "A" };
        var properties = new Dictionary<string, object?> { ["p"] = 1L };
        bool changed = false;
        database.Catalog.BeforePropertyKeyLookup = _ =>
        {
            if (changed) { return; }
            changed = true;
            labels.Clear();
            properties["fresh"] = 1L;
        };

        // Act
        try
        {
            if (edge)
            {
                var inserted = await database.CreateRelationshipAsync(session, endpoint.Id, endpoint.Id, "R", properties, token);
                inserted.Properties.Keys.ShouldBe(["p"]);
            }
            else
            {
                var inserted = await database.CreateNodeAsync(session, labels, properties, token);
                inserted.Labels.ShouldBe(["A"]);
                inserted.Properties.Keys.ShouldBe(["p"]);
            }
        }
        finally { database.Catalog.BeforePropertyKeyLookup = null; }

        // Assert
        changed.ShouldBeTrue();
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
    }

    private static int CatalogRecords(GraphDatabase database)
    {
        using var cursor = database.DataStorage.GetUnitIterator(0);
        int count = 0;
        while (cursor.MoveNext()) { count++; }
        return count;
    }
}
