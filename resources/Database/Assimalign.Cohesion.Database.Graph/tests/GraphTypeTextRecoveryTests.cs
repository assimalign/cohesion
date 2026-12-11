using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphTypeTextRecoveryTests
{
    private const string initial = "ALTER CURRENT GRAPH TYPE SET {(:Person =>),(:Place =>),(:Person)-[:VISITS => {count :: INT64}]->(:Place)}";
    private const string alter = "ALTER CURRENT GRAPH TYPE ALTER {(:Person)-[:VISITS => {count :: INT64 NOT NULL, note :: STRING}]->(:Place)}";
    private const string replacement = "ALTER CURRENT GRAPH TYPE SET {(:\"Person\" =>), (:\"Place\" =>), (:\"Person\")-[:\"VISITS\" => {\"count\" :: INT64 NOT NULL, \"note\" :: STRING}]->(:\"Place\")}";

    [Theory(DisplayName = "Cohesion Test [Graph] - Text edge ALTER: same-name crash replacement recovers exact state twice (#1806)")]
    [InlineData("tombstones")]
    [InlineData("edge:VISITS")]
    [InlineData("commit-record")]
    [InlineData("committed")]
    public Task Execute_SameNameEdgeAlterCrash_ShouldRecoverExactStateAsync(string boundary)
        => CheckRecoveryAsync(boundary, null);

    [Theory(DisplayName = "Cohesion Test [Graph] - Mode: an interrupted close or reopen recovers the complete type twice")]
    [InlineData("tombstones", "CLOSED")]
    [InlineData("marker", "CLOSED")]
    [InlineData("commit-record", "CLOSED")]
    [InlineData("committed", "CLOSED")]
    [InlineData("tombstones", "OPEN")]
    [InlineData("marker", "OPEN")]
    [InlineData("commit-record", "OPEN")]
    [InlineData("committed", "OPEN")]
    public Task Execute_ModeChangeCrash_ShouldRecoverExactStateAsync(string boundary, string mode)
        => CheckRecoveryAsync(boundary, mode);

    private static async Task CheckRecoveryAsync(string boundary, string? mode)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("text-type-crash", new() { StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("source", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(initial, cancellationToken: token);
        await session.ExecuteAsync("INSERT (:Person)-[:VISITS {count:1}]->(:Place)", cancellationToken: token);
        string previous = (string)(await GraphCatalogIntrospectionTests.Rows(session, "SHOW CURRENT GRAPH TYPE"))[0][2]!;
        if (mode == "OPEN") { await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: token); }
        string change = mode is null ? alter : "ALTER CURRENT GRAPH TYPE " + mode;
        int captured = 0;
        database.Catalog.AfterGraphTypeMutation = stage =>
        {
            if (stage != boundary) { return; }
            Capture();
            throw new InvalidOperationException("Abandon text edge ALTER at " + stage);
        };
        // Act
        try
        {
            if (boundary == "commit-record")
            {
                FaultInjectingJournalStorageStrategy.BeforeCommitFlush = () => { strategy.CopyDatabase("source", "image"); captured++; };
                await session.ExecuteAsync(change, cancellationToken: token);
            }
            else if (boundary == "committed") { await session.ExecuteAsync(change, cancellationToken: token); Capture(); }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(change, cancellationToken: token));
                error.InnerException.ShouldBeOfType<InvalidOperationException>();
            }
        }
        finally { database.Catalog.AfterGraphTypeMutation = null; FaultInjectingJournalStorageStrategy.BeforeCommitFlush = null; }
        // Assert
        captured.ShouldBe(1);
        bool committed = boundary is "commit-record" or "committed";
        for (int reopen = 0; reopen < 2; reopen++)
        {
            var image = await engine.OpenDatabaseAsync("image", token);
            await using (var reader = await image.CreateSessionAsync(token))
            {
                bool closed = committed ? mode == "CLOSED" : mode == "OPEN";
                bool changedEdge = mode is null && committed;
                var row = (await GraphCatalogIntrospectionTests.Rows(reader, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem();
                row[1].ShouldBe(closed ? "CLOSED" : "OPEN");
                row[2].ShouldBe(changedEdge ? replacement : closed ? previous + " CLOSED" : previous);
                (await GraphCatalogIntrospectionTests.Rows(reader, "MATCH (n) RETURN count(n)")).ShouldHaveSingleItem()[0].ShouldBe(2L);
                (await GraphCatalogIntrospectionTests.Rows(reader, "MATCH (:Person)-[r:VISITS]->(:Place) RETURN r.count")).ShouldHaveSingleItem()[0].ShouldBe(1L);
                var schema = GraphSchema.Open(image, reader);
                (await schema.GetGraphTypeAsync(token))!.EdgeTypes.ShouldHaveSingleItem().Properties.Count.ShouldBe(changedEdge ? 2 : 1);
                var context = await image.Coordinator.BeginAsync(Transactions.IsolationLevel.Snapshot, token);
                try { image.Catalog.HasPropertyKey("note", context.Snapshot).ShouldBe(changedEdge); }
                finally { await image.Coordinator.RollbackAsync(context, token); }
                if (mode is not null)
                {
                    await using var transaction = await reader.BeginTransactionAsync(Transactions.IsolationLevel.Snapshot, token);
                    if (closed)
                    {
                        var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
                            await reader.ExecuteAsync("INSERT ()", cancellationToken: token));
                        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03014");
                    }
                    else { await reader.ExecuteAsync("INSERT ()", cancellationToken: token); }
                    await transaction.RollbackAsync(token);
                }
            }
            await image.DisposeAsync();
        }
        void Capture()
        {
            database.DataStorage.WriteBackDirtyPages(int.MaxValue);
            database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
            strategy.CopyDatabase("source", "image"); captured++;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closed type recovery: a copied store enforces endpoint label removal until its edge is deleted")]
    public async Task OpenDatabaseAsync_CopiedClosedStore_ShouldEnforceRecoveredEndpointUntilEdgeDeletionAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("closed-endpoint-recovery", new() { StorageStrategy = strategy,
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1), MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("source", token);
        await using (var writer = await database.CreateSessionAsync(token))
        {
            await writer.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:Person =>), (:Member =>), (:Place =>), (:Person)-[:VISITS =>]->(:Place)} CLOSED", cancellationToken: token);
            await writer.ExecuteAsync("INSERT (:Person:Member)-[:VISITS]->(:Place)", cancellationToken: token);
        }
        database.DataStorage.WriteBackDirtyPages(int.MaxValue);
        database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
        strategy.CopyDatabase("source", "image");

        // Act
        await using var image = await engine.OpenDatabaseAsync("image", token);
        await using var reader = await image.CreateSessionAsync(token);
        const string remove = "MATCH (n:Member) REMOVE n:Person";
        var refusal = await Should.ThrowAsync<DatabaseException>(async () => await reader.ExecuteAsync(remove, cancellationToken: token));

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        (await GraphCatalogIntrospectionTests.Rows(reader, "MATCH (:Person)-[r:VISITS]->(:Place) RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
        await reader.ExecuteAsync("MATCH ()-[r:VISITS]->() DELETE r", cancellationToken: token);
        await reader.ExecuteAsync(remove, cancellationToken: token);
        (await GraphCatalogIntrospectionTests.Rows(reader, "MATCH (n:Person) RETURN count(n)")).ShouldHaveSingleItem()[0].ShouldBe(0L);
        (await GraphCatalogIntrospectionTests.Rows(reader, "MATCH (n:Member) RETURN count(n)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text edge ALTER: cancellation before edge validation preserves type and data (#1806)")]
    public async Task Execute_CanceledEdgeValidation_ShouldPreservePreviousTypeAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("text-type-cancel", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync(initial, cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("INSERT (:Person)-[:VISITS {count:1}]->(:Place)", cancellationToken: CancellationToken.None);
        string previous = (string)(await GraphCatalogIntrospectionTests.Rows(session, "SHOW CURRENT GRAPH TYPE"))[0][2]!;
        using var cancellation = new CancellationTokenSource();
        int validations = 0;
        database.Catalog.BeforeGraphTypeValidation = name => { name.ShouldBe("VISITS"); validations++; cancellation.Cancel(); };
        // Act
        try { await Should.ThrowAsync<OperationCanceledException>(async () => await session.ExecuteAsync(alter, cancellationToken: cancellation.Token)); }
        finally { database.Catalog.BeforeGraphTypeValidation = null; }
        var metrics = session.LastStatementMetrics!;
        // Assert
        validations.ShouldBe(1);
        metrics.Memory.ActiveLeases.ShouldBe(0);
        (await GraphCatalogIntrospectionTests.Rows(session, "SHOW CURRENT GRAPH TYPE")).ShouldHaveSingleItem()[2].ShouldBe(previous);
        (await GraphCatalogIntrospectionTests.Rows(session, "MATCH (:Person)-[r:VISITS]->(:Place) RETURN r.count")).ShouldHaveSingleItem()[0].ShouldBe(1L);
        await session.ExecuteAsync("INSERT (:Person)-[:VISITS]->(:Place)", cancellationToken: CancellationToken.None);
    }
}
