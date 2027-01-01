using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed partial class GraphRelationshipTypeAnchorTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - A pinned history of updates costs one rare posting throughout (#1746)")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Plan_UpdatedPosting_ShouldKeepRareAnchorAsync(bool relationship, bool rollback)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("posting-history", new() { MaintenanceInterval = TimeSpan.FromDays(1) });
        var db = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        // Without its signal the index worker sleeps. Only the purge removes old entries then.
        db.Store.IndexPruning.Filled = null;
        await using var writer = await db.CreateSessionAsync(CancellationToken.None);
        await using var reader = await db.CreateSessionAsync(CancellationToken.None);
        string keys = string.Join(',', Enumerable.Range(0, relationship ? 63 : 20));
        await GraphStatements.RunAsync(writer, $"FOR k IN [{keys}] INSERT " +
            (relationship ? "(:Common)" : "(:Common)-[:T]->(:Leaf)"));
        await GraphStatements.RunAsync(writer, relationship
            ? "INSERT (:Common)-[:Rare {w:0}]->()" : "INSERT (:Common)-[:T]->(:Rare {w:0})");
        string match = relationship
            ? "MATCH p = (a:Common)-[:Rare]->(b) RETURN p" : "MATCH p = (a:Common)-[:T]->(b:Rare) RETURN p";
        string update = relationship ? "MATCH ()-[r:Rare]->() SET r.w=" : "MATCH (n:Rare) SET n.w=";
        await using var pin = await reader.BeginTransactionAsync(Transactions.IsolationLevel.Snapshot, CancellationToken.None);
        await using var transaction = await writer.BeginTransactionAsync(CancellationToken.None);

        // Act
        for (int i = 1; i <= 80; i++) { await GraphStatements.RunAsync(writer, update + i); }
        var paths = await CheckAnchorAsync();
        db.Coordinator.RunVersionPurgePass(CancellationToken.None).ShouldBe(0);
        (await CheckAnchorAsync()).ShouldBe(paths);
        if (rollback) { await transaction.RollbackAsync(CancellationToken.None); }
        else { await transaction.CommitAsync(CancellationToken.None); }
        (await CheckAnchorAsync()).ShouldBe(paths);
        await pin.RollbackAsync(CancellationToken.None);
        long purged = db.Coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        (await CheckAnchorAsync()).ShouldBe(paths);
        // Each old version has a record, a directory entry and a posting. An edge has two adjacency entries too.
        purged.ShouldBe(rollback ? 0 : relationship ? 400 : 240);

        async Task<List<string>> CheckAnchorAsync()
        {
            long nodes = db.Store.NodeRecordsDecoded;
            long labels = db.Store.LabelEntriesVisited;
            long types = db.Store.RelationshipTypeEntriesVisited;
            long estimate = relationship ? db.Store.EstimateRelationshipTypeCount("Rare") : db.Store.EstimateLabelCount("Rare");
            estimate.ShouldBe(1);
            var anchor = await AnchorAsync(writer, match);
            anchor[2].ShouldBe(relationship ? "RelationshipTypeScan" : "LabelScan");
            anchor[3].ShouldBe("Rare");
            anchor[6].ShouldBe(1L);
            db.Store.NodeRecordsDecoded.ShouldBe(nodes);
            db.Store.LabelEntriesVisited.ShouldBe(labels);
            db.Store.RelationshipTypeEntriesVisited.ShouldBe(types);

            var result = await MatchAsync(db, writer, match);
            result.Paths.ShouldHaveSingleItem();
            (db.Store.LabelEntriesVisited - labels).ShouldBe(relationship ? 0 : 1);
            (db.Store.RelationshipTypeEntriesVisited - types).ShouldBe(relationship ? 1 : 0);
            (db.Store.NodeRecordsDecoded - nodes).ShouldBe(2);
            // A label supplies one endpoint. The incident edge costs a separate unit.
            result.Budget.Physical.ShouldBe(relationship ? 1 : 2);
            if (!relationship)
            {
                (await RowsAsync(writer, "MATCH (b:Rare) RETURN 1")).ShouldHaveSingleItem();
                writer.LastStatementMetrics!.Physical.ShouldBe(1);
            }
            return result.Paths;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A rolled-back deletion keeps the plan at the rare anchor before maintenance (#1746)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plan_RolledBackDeletion_ShouldKeepRareAnchorAsync(bool relationship)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("posting-restore", new() { MaintenanceInterval = TimeSpan.FromDays(1) });
        var db = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "FOR k IN [0,1,2,3,4,5,6,7] INSERT (:Common)-[:Often]->()");
        await GraphStatements.RunAsync(session, "INSERT (:Common)-[:Often]->()-[:Seldom]->(:Rare)");
        string match = relationship ? "MATCH ()-[:Often]->()-[:Seldom]->() RETURN 1" : "MATCH (:Common)-[]->()-[]->(:Rare) RETURN 1";
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "MATCH (n:Common) DETACH DELETE n");
        db.Store.EstimateLabelCount("Common").ShouldBe(0);
        db.Store.EstimateRelationshipTypeCount("Often").ShouldBe(0);

        // Act
        await transaction.RollbackAsync(CancellationToken.None);
        var anchor = await AnchorAsync(session, match);

        // Assert
        db.Store.EstimateLabelCount("Common").ShouldBe(9);
        db.Store.EstimateRelationshipTypeCount("Often").ShouldBe(9);
        anchor[3].ShouldBe(relationship ? "Seldom" : "Rare");
        anchor[6].ShouldBe(1L);
        (await RowsAsync(session, match)).ShouldHaveSingleItem();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A rolled-back population leaves its estimate before and after maintenance (#1746)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plan_RolledBackPopulation_ShouldEstimateZeroAsync(bool relationship)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("posting-rollback", new() { MaintenanceInterval = TimeSpan.FromDays(1) });
        var db = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, relationship ? "INSERT ()-[:Keep]->()" : "INSERT (:Keep)");
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, relationship
            ? "INSERT ()-[:Keep]->(), ()-[:RolledBack]->()" : "INSERT (:Keep), (:RolledBack)");
        Estimate("Keep").ShouldBe(2);
        Estimate("RolledBack").ShouldBe(1);

        // Act
        await transaction.RollbackAsync(CancellationToken.None);
        long[] estimates = [Estimate("Keep"), Estimate("RolledBack")];
        long purged = db.Coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        estimates.ShouldBe([1L, 0L]);
        purged.ShouldBe(0);
        Estimate("Keep").ShouldBe(1);
        Estimate("RolledBack").ShouldBe(0);
        (await RowsAsync(session, relationship ? "MATCH ()-[:Keep]->() RETURN 1" : "MATCH (n:Keep) RETURN 1")).ShouldHaveSingleItem();

        long Estimate(string name) => relationship ? db.Store.EstimateRelationshipTypeCount(name) : db.Store.EstimateLabelCount(name);
    }
}
