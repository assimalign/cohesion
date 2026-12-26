using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

/// <summary>
/// Compares the planner estimates with the postings left by writes, undo and recovery.
/// </summary>
public sealed partial class GraphPostingCountTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Deleting a posting lowers its estimate before commit (#1746)")]
    public async Task Execute_Removals_ShouldDecrementOnlyAffectedCountsAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:N:Keep)-[:T]->(:Keep), (:N), ()-[:T]->()");
        var store = database.Store;
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        await GraphStatements.RunAsync(session, "MATCH (n:N:Keep) REMOVE n:N");
        store.EstimateLabelCount("N").ShouldBe(1);
        store.EstimateLabelCount("Keep").ShouldBe(2);
        await GraphStatements.RunAsync(session, "MATCH (n:N) DELETE n");
        store.EstimateLabelCount("N").ShouldBe(0);
        await GraphStatements.RunAsync(session, "MATCH (n:Keep)-[:T]->() DETACH DELETE n");
        store.EstimateLabelCount("Keep").ShouldBe(1);
        store.EstimateRelationshipTypeCount("T").ShouldBe(1);
        await GraphStatements.RunAsync(session, "MATCH ()-[r:T]->() DELETE r");

        // Assert
        store.EstimateRelationshipTypeCount("T").ShouldBe(0);
        await transaction.CommitAsync(CancellationToken.None);
        Refresh(database).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A deletion repeated after a failure has a nonnegative cost before maintenance (#1746)")]
    public async Task Estimate_DeleteAfterFailure_ShouldKeepEstimatesNonnegativeAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:N:O)-[:T]->()");
        Count(database, ["N"], ["T"]);
        const string remove = "MATCH (n:N) DETACH DELETE n";
        // The second label is the last posting of the deletion, so both counts already went down.
        int labels = 0;
        database.Store.OnLabelIndexChanged = () => { if (++labels == 2) { throw new InvalidOperationException("Interrupted posting"); } };
        try { await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, remove)); }
        finally { database.Store.OnLabelIndexChanged = null; }
        (await GraphStatements.RowsAsync(session, "MATCH (n:N)-[:T]->() RETURN 1")).ShouldHaveSingleItem();

        // Act
        await GraphStatements.RunAsync(session, remove);

        // Assert
        long[] estimates = [database.Store.EstimateLabelCount("N"), database.Store.EstimateRelationshipTypeCount("T")];
        estimates.ShouldBe([0L, 0L]);
        Refresh(database).ShouldBe(2);
        await GraphStatements.RunAsync(session, "INSERT (:N)-[:T]->()");
        database.Store.EstimateLabelCount("N").ShouldBe(1);
        database.Store.EstimateRelationshipTypeCount("T").ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A savepoint restores both postings beside an uncommitted insert (#1746)")]
    public async Task Refresh_SavepointUndo_ShouldIncludeTheActiveWriterAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:N {k:1})-[:T]->()");
        Count(database, ["N"], ["T"]);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:N {k:2})-[:T]->()");
        await GraphStatements.RunAsync(session, "SAVEPOINT s");
        await GraphStatements.RunAsync(session, "MATCH (n:N {k:1}) DETACH DELETE n");

        // Act
        await GraphStatements.RunAsync(session, "ROLLBACK TO SAVEPOINT s");
        long[] estimates = [database.Store.EstimateLabelCount("N"), database.Store.EstimateRelationshipTypeCount("T")];
        int ranges = Refresh(database);

        // Assert
        estimates.ShouldBe([2L, 2L]);
        ranges.ShouldBe(2);
        database.Store.EstimateLabelCount("N").ShouldBe(2);
        database.Store.EstimateRelationshipTypeCount("T").ShouldBe(2);
        await transaction.CommitAsync(CancellationToken.None);
        Refresh(database).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - An interrupted statement invalidates all counts of its posting tree (#1746)")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Refresh_InterruptedStatement_ShouldRestoreThePreviousPopulationAsync(bool relationship, bool cancel)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:A)-[:R]->(:B), ()-[:S]->()");
        Count(database, ["A", "B"], ["R", "S"]);
        string insert = relationship ? "INSERT ()-[:R]->(), ()-[:R]->()" : "INSERT (:A), (:A)";
        string delete = relationship ? "MATCH ()-[r:R]->() DELETE r" : "MATCH (a:A) REMOVE a:A";
        var failure = new InvalidOperationException("Interrupted posting");
        using var cancellation = new CancellationTokenSource();
        int changes = 0;
        void Interrupt()
        {
            changes++;
            if (cancel) { cancellation.Cancel(); }
            else if (changes == 2) { throw failure; }
        }
        if (relationship) { database.Store.OnRelationshipTypeIndexChanged = Interrupt; }
        else { database.Store.OnLabelIndexChanged = Interrupt; }

        // Act
        try
        {
            if (cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await session.ExecuteAsync(delete, cancellationToken: cancellation.Token));
            }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () =>
                    await session.ExecuteAsync(insert, cancellationToken: CancellationToken.None));
                error.InnerException.ShouldBeSameAs(failure);
            }
        }
        finally
        {
            database.Store.OnLabelIndexChanged = null;
            database.Store.OnRelationshipTypeIndexChanged = null;
        }

        // Assert
        changes.ShouldBe(cancel ? 1 : 2);
        Refresh(database).ShouldBe(2);
        database.Store.EstimateLabelCount("A").ShouldBe(1);
        database.Store.EstimateLabelCount("B").ShouldBe(1);
        database.Store.EstimateRelationshipTypeCount("R").ShouldBe(1);
        database.Store.EstimateRelationshipTypeCount("S").ShouldBe(1);
        Refresh(database).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Maintenance counts only the two rolled-back ranges even after cancellation (#1746)")]
    public async Task Refresh_CanceledPass_ShouldKeepOnlyTouchedRangesAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:A)-[:R]->(:B), ()-[:S]->()");
        Count(database, ["A", "B"], ["R", "S"]);
        Refresh(database).ShouldBe(0);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:A)-[:R]->()");
        await transaction.RollbackAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        database.Store.AfterIndexPrune = cancellation.Cancel;

        // Act
        try { Should.Throw<OperationCanceledException>(() => database.Coordinator.RunVersionPurgePass(cancellation.Token)); }
        finally { database.Store.AfterIndexPrune = null; }

        // Assert
        Refresh(database).ShouldBe(2);
        database.Store.EstimateLabelCount("A").ShouldBe(1);
        database.Store.EstimateRelationshipTypeCount("R").ShouldBe(1);
        Refresh(database).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Maintenance counts zero when the first postings roll back (#1746)")]
    public async Task Refresh_FirstTransactionRolledBack_ShouldRecountBothRangesAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:First)-[:Initial]->()");
        Count(database, ["First"], ["Initial"]);

        // Act
        await transaction.RollbackAsync(CancellationToken.None);
        int ranges = Refresh(database);

        // Assert
        ranges.ShouldBe(2);
        database.Store.EstimateLabelCount("First").ShouldBe(0);
        database.Store.EstimateRelationshipTypeCount("Initial").ShouldBe(0);
        Refresh(database).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A failed first posting leaves nothing to recount (#1746)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_FirstWriteInterrupted_ShouldAllowAMissingTreeAsync(bool relationship)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        string insert = relationship ? "INSERT ()-[:Initial]->()" : "INSERT (:First)";
        if (relationship) { database.Store.OnRelationshipTypeIndexChanged = cancellation.Cancel; }
        else { database.Store.OnLabelIndexChanged = cancellation.Cancel; }

        // Act
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(async () =>
                await session.ExecuteAsync(insert, cancellationToken: cancellation.Token));
        }
        finally
        {
            database.Store.OnLabelIndexChanged = null;
            database.Store.OnRelationshipTypeIndexChanged = null;
        }

        // Assert
        cancellation.IsCancellationRequested.ShouldBeTrue();
        Refresh(database).ShouldBe(0);
        await GraphStatements.RunAsync(session, insert);
        long estimate = relationship ? database.Store.EstimateRelationshipTypeCount("Initial")
            : database.Store.EstimateLabelCount("First");
        estimate.ShouldBe(1);
        Refresh(database).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Reopening counts only versions without a deleter (#1746)")]
    public async Task Open_DeletedVersions_ShouldCountOnlyLivePostingsAsync()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("graph-postings-");
        try
        {
            await using (var engine = CreateEngine(root.FullName))
            {
                var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
                await using var writer = await database.CreateSessionAsync(CancellationToken.None);
                await using var reader = await database.CreateSessionAsync(CancellationToken.None);
                await GraphStatements.RunAsync(writer, "INSERT (:N {k:1})-[:T]->(), (:N {k:2})-[:T]->()");
                await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
                await GraphStatements.RunAsync(writer, "MATCH (n:N)-[r:T]->() SET n.v=1, r.v=2");
                await GraphStatements.RunAsync(writer, "MATCH (n:N {k:2}) DETACH DELETE n");
                (await GraphStatements.RowsAsync(reader, "MATCH (n:N)-[:T]->() RETURN n.k")).Count.ShouldBe(2);
                await pin.RollbackAsync(CancellationToken.None);
            }

            // Act
            await using var reopened = CreateEngine(root.FullName);
            var restored = await reopened.OpenDatabaseAsync("graph", CancellationToken.None);

            // Assert
            restored.Store.EstimateLabelCount("N").ShouldBe(1);
            restored.Store.EstimateRelationshipTypeCount("T").ShouldBe(1);
            Refresh(restored).ShouldBe(0);
        }
        finally { root.Delete(recursive: true); }
    }

    private static GraphDatabaseEngine CreateEngine(FileSystemPath? root = null)
        => GraphDatabaseEngine.Create("posting-counts", new() { RootPath = root, MaintenanceInterval = TimeSpan.FromDays(1) });

    // The first question about a name counts its postings. The number follows every later change.
    private static void Count(GraphDatabase database, string[] labels, string[] types)
    {
        foreach (string label in labels) { database.Store.EstimateLabelCount(label).ShouldBe(1); }
        foreach (string type in types) { database.Store.EstimateRelationshipTypeCount(type).ShouldBe(1); }
    }

    private static int Refresh(GraphDatabase database)
    {
        int ranges = -1;
        database.Store.AfterPostingCountRefresh = count => ranges = count;
        try { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
        finally { database.Store.AfterPostingCountRefresh = null; }
        return ranges;
    }
}
