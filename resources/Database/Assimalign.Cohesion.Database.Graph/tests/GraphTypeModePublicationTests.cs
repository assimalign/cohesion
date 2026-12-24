using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphTypeModePublicationTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Close: an ended writer cannot erase its successor's pending mode")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseGraphTypeAsync_EndedWriterAtMarkerPublication_ShouldPreserveClosedModeAsync(bool publish)
    {
        // Arrange: teardown releases a writer lock before its interrupted statement finishes unwinding.
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("close-handoff", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}", token);
        var ended = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        await database.Coordinator.RollbackAsync(ended, token);
        int visits = 0;
        database.Catalog.AfterGraphTypeMutation = stage =>
        {
            if (stage != "marker") { return; }
            visits++;
            if (publish)
            {
                Should.Throw<InvalidOperationException>(() => database.Catalog.TrackGraphTypeMode(ended, GraphTypeDeclaration.Create()));
            }
            else
            {
                // A resumed data statement may still consult the hint before its next physical apply refuses it.
                database.Catalog.ClosedEndpoints.ShouldBeNull();
            }
        };

        // Act
        try { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE CLOSED", token); }
        finally { database.Catalog.AfterGraphTypeMutation = null; }

        // Assert: both the committed marker and the next data writer observe the close.
        visits.ShouldBe(1);
        ((await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE", token)).SingleOrDefault()?[1]).ShouldBe("CLOSED");
        var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
            await database.CreateNodeAsync(session, [], cancellationToken: token));
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03014");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closed type ADD: the next label removal enforces the added edge type on existing nodes")]
    public async Task Execute_AddEdgeTypeWhileClosed_ShouldEnforceNewEndpointOnLabelRemovalAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-edge-add", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:A =>), (:B =>), (:Member =>)} CLOSED", cancellationToken: token);
        await session.ExecuteAsync("INSERT (:A), (:B:Member)", cancellationToken: token);

        // Act
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE ADD {(:A)-[:R =>]->(:B)}", cancellationToken: token);
        await session.ExecuteAsync("MATCH (a:A), (b:B) INSERT (a)-[:R]->(b)", cancellationToken: token);
        var refusal = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("MATCH (b:Member) REMOVE b:B", cancellationToken: token));

        // Assert
        refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03013");
        (await GraphStatements.RowsAsync(session, "MATCH (:A)-[r:R]->(:B) RETURN count(r)")).ShouldHaveSingleItem()[0].ShouldBe(1L);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Closed label removal: dependent edge types add no per-write catalog reads")]
    public async Task Execute_IsolatedClosedNodeWithManyEdgeTypes_ShouldKeepCatalogReadsFixedAsync()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("closed-edge-lookup", new());

        async Task<int> CountReads(int edgeCount)
        {
            var database = await engine.CreateDatabaseAsync("graph" + edgeCount, token);
            await using var session = await database.CreateSessionAsync(token);
            var edges = Enumerable.Range(0, edgeCount).Select(i => $"(:A)-[:R{i} =>]->(:B)");
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {" +
                string.Join(", ", new[] { "(:A =>)", "(:B =>)" }.Concat(edges)) + "}", token);
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE CLOSED", token);
            await database.CreateNodeAsync(session, ["A", "B"], cancellationToken: token);
            int reads = 0;
            long decoded = database.Store.IncidentRecordsDecoded;

            // Act
            database.Catalog.BeforeRecordRead = () => reads++;
            try { await session.ExecuteAsync("MATCH (n:A) REMOVE n:A", cancellationToken: token); }
            finally { database.Catalog.BeforeRecordRead = null; }

            database.Store.IncidentRecordsDecoded.ShouldBe(decoded);
            return reads;
        }

        // Assert
        int single = await CountReads(1);
        single.ShouldBeGreaterThan(0);
        (await CountReads(48)).ShouldBe(single);
    }


    [Theory(DisplayName = "Cohesion Test [Graph] - Open: the smallest admitted validation budget always permits reopening")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenGraphTypeAsync_MinimumBudget_ShouldAdmitWideningAsync(bool setType)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("reopen", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        if (setType) { await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:A =>)} CLOSED", cancellationToken: token); }
        var open = GraphQueryRequest.FromGql("ALTER CURRENT GRAPH TYPE OPEN", null, new GraphQueryLimits { WorkUnits = 1, MemoryBytes = 1 });

        // Act
        await session.ExecuteAsync(open, token);
        await session.ExecuteAsync(open, token);

        // Assert
        ((await GraphStatements.RowsAsync(session, "SHOW CURRENT GRAPH TYPE", token)).SingleOrDefault()?[1]).ShouldBe(setType ? "OPEN" : null);
        await database.CreateNodeAsync(session, [], cancellationToken: token);
    }

}
