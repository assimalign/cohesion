using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed partial class GraphPostingCountTests
{
    [Fact(DisplayName = "Cohesion Test [Graph] - Maintenance corrects the number of a long range after a failed statement (#1535)")]
    public async Task Refresh_LongRangeAfterFailedStatement_ShouldDropItsChangesAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        database.Store.PostingCountLimit = 10;
        await InsertNodesAsync(session, 1, 40);
        database.Store.EstimateLabelCount("N").ShouldBe(40);
        int changes = 0;
        database.Store.OnLabelIndexChanged = () => { if (++changes == 2) { throw new InvalidOperationException("Interrupted posting"); } };
        try { await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "INSERT (:N:O)")); }
        finally { database.Store.OnLabelIndexChanged = null; }
        database.Store.EstimateLabelCount("N").ShouldBe(41);

        // Act
        int ranges = Refresh(database);

        // Assert
        ranges.ShouldBe(1);
        database.Store.EstimateLabelCount("N").ShouldBe(40);
        Refresh(database).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Maintenance corrects the number of a long range after an undo that ran twice (#1535)")]
    public async Task Refresh_LongRangeAfterRestartedUndo_ShouldRestoreThePopulationAsync()
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        database.Store.PostingCountLimit = 10;
        await InsertNodesAsync(session, 1, 40);
        database.Store.EstimateLabelCount("N").ShouldBe(40);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "SAVEPOINT s");
        await InsertNodesAsync(session, 41, 45);
        SetBatchObserver(database.Coordinator.VersionStore, () => throw new InvalidOperationException("Interrupted undo"));
        try { await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "ROLLBACK TO SAVEPOINT s")); }
        finally { SetBatchObserver(database.Coordinator.VersionStore, null); }
        await transaction.RollbackAsync(CancellationToken.None);
        database.Store.EstimateLabelCount("N").ShouldBe(35);

        // Act
        int ranges = Refresh(database);

        // Assert
        ranges.ShouldBe(1);
        database.Store.EstimateLabelCount("N").ShouldBe(40);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Every maintenance pass renews an estimate until the range is short enough to count (#1535)")]
    public async Task Refresh_EstimateWithDeadPostings_ShouldFollowThePruningAsync()
    {
        // Arrange: a snapshot keeps the postings of three versions of each node.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        database.Store.PostingCountLimit = 10;
        await InsertNodesAsync(session, 1, 20);
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        // Without the label in the pattern, planning does not ask for its number yet.
        await GraphStatements.RunAsync(session, "MATCH (n) SET n.v=1");
        await GraphStatements.RunAsync(session, "MATCH (n) SET n.v=2");
        database.Store.EstimateLabelCount("N").ShouldBe(60);
        Refresh(database).ShouldBe(0);
        database.Store.EstimateLabelCount("N").ShouldBe(60);

        // Act / Assert: the range shrinks to its live postings, and the changes since then are exact.
        await pin.RollbackAsync(CancellationToken.None);
        Refresh(database).ShouldBe(0);
        database.Store.EstimateLabelCount("N").ShouldBe(20);
        await using var second = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await GraphStatements.RunAsync(session, "MATCH (n:N) WHERE n.k > 5 DETACH DELETE n");
        Refresh(database).ShouldBe(0);
        database.Store.EstimateLabelCount("N").ShouldBe(5, "The range still holds 20 postings, which is not closer.");
        await second.RollbackAsync(CancellationToken.None);
        Refresh(database).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A counted range that became too long is estimated again after its pruning (#1535)")]
    public async Task Refresh_MarkedRangeOverTheLimit_ShouldRenewItsEstimateAsync()
    {
        // Arrange: a range that was counted holds three versions of each node when a rollback marks it.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        await InsertNodesAsync(session, 1, 20);
        database.Store.EstimateLabelCount("N").ShouldBe(20);
        await using var pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await GraphStatements.RunAsync(session, "MATCH (n) SET n.v=1");
        await GraphStatements.RunAsync(session, "MATCH (n) SET n.v=2");
        await using (var transaction = await session.BeginTransactionAsync(CancellationToken.None))
        {
            await InsertNodesAsync(session, 21, 21);
            await transaction.RollbackAsync(CancellationToken.None);
        }
        database.Store.PostingCountLimit = 10;
        Refresh(database).ShouldBe(1);
        database.Store.EstimateLabelCount("N").ShouldBe(60);

        // Act
        await pin.RollbackAsync(CancellationToken.None);
        int ranges = Refresh(database);

        // Assert
        ranges.ShouldBe(0);
        database.Store.EstimateLabelCount("N").ShouldBe(20);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A count replaces an estimate that was too low (#1535)")]
    public async Task Refresh_LowEstimateOfACountableRange_ShouldTakeTheCountAsync()
    {
        // Arrange: each round empties other pages, and the lowest estimate stays.
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await InsertNodesAsync(session, 1, 2_000);
        database.Store.PostingCountLimit = 10;
        _ = database.Store.EstimateLabelCount("N");
        for (int from = 0; from < 2_000; from += 200)
        {
            await GraphStatements.RunAsync(session, $"MATCH (n) WHERE n.k > {from} AND n.k < {from + 100} AND n.k % 25 <> 0 DELETE n");
            Refresh(database).ShouldBe(0);
        }
        database.Store.EstimateLabelCount("N").ShouldBeLessThan(1_040);
        database.Store.PostingCountLimit = 16_384;

        // Act
        int ranges = Refresh(database);

        // Assert
        ranges.ShouldBe(0);
        database.Store.EstimateLabelCount("N").ShouldBe(1_040);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A first count between a write to the tree and its number is repeated (#1535)")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Estimate_FirstCountInsideAWrite_ShouldBeCorrectedAsync(bool relationship, bool delete)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:N {k:1})-[:T {k:1}]->(), (:N {k:2})-[:T {k:2}]->()");
        long first = -1;
        void CountOnce() => first = first >= 0 ? first : Estimate();
        if (relationship) { database.Store.OnRelationshipTypeIndexChanged = CountOnce; }
        else { database.Store.OnLabelIndexChanged = CountOnce; }

        // Act
        try
        {
            await GraphStatements.RunAsync(session, (relationship, delete) switch
            {
                (false, false) => "INSERT (:N)",
                (false, true) => "MATCH (n {k:1}) REMOVE n:N",
                (true, false) => "INSERT ()-[:T]->()",
                (true, true) => "MATCH ()-[r {k:1}]->() DELETE r",
            });
        }
        finally
        {
            database.Store.OnLabelIndexChanged = null;
            database.Store.OnRelationshipTypeIndexChanged = null;
        }

        // Assert: the first count already includes the change, so the number is one off until the pass.
        int expected = delete ? 1 : 3;
        first.ShouldBe(expected);
        Refresh(database).ShouldBe(1);
        Estimate().ShouldBe(expected);
        Refresh(database).ShouldBe(0);

        long Estimate() => relationship ? database.Store.EstimateRelationshipTypeCount("T") : database.Store.EstimateLabelCount("N");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - A first count that a change overtakes is repeated (#1535)")]
    [InlineData("insert", 2)]
    [InlineData("rollback", 1)]
    [InlineData("failure", 1)]
    public async Task Estimate_ChangeOvertakesTheFirstCount_ShouldBeCorrectedAsync(string change, int expected)
    {
        // Arrange
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "INSERT (:N)");
        using var counted = new ManualResetEventSlim();
        using var changed = new ManualResetEventSlim();
        database.Store.AfterFirstPostingCount = () => { counted.Set(); changed.Wait(TimeSpan.FromSeconds(30)); };
        Task<long>? count = null;

        // Act
        switch (change)
        {
            case "insert":
                StartCount();
                await GraphStatements.RunAsync(session, "INSERT (:N)");
                break;
            case "rollback":
                await using (var transaction = await session.BeginTransactionAsync(CancellationToken.None))
                {
                    await GraphStatements.RunAsync(session, "INSERT (:N)");
                    StartCount();
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                break;
            default:
                int changes = 0;
                database.Store.OnLabelIndexChanged = () =>
                {
                    if (++changes == 1) { return; }
                    StartCount();
                    throw new InvalidOperationException("Interrupted posting");
                };
                try { await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "INSERT (:N:O)")); }
                finally { database.Store.OnLabelIndexChanged = null; }
                break;
        }
        changed.Set();

        // Assert
        (await count.ShouldNotBeNull()).ShouldBe(change == "insert" ? 1 : 2);
        Refresh(database).ShouldBe(1);
        database.Store.EstimateLabelCount("N").ShouldBe(expected);
        Refresh(database).ShouldBe(0);

        void StartCount()
        {
            count = Task.Factory.StartNew(() => database.Store.EstimateLabelCount("N"), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            counted.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - First counts beside writes and rollbacks are right after a maintenance pass (#1535)")]
    public async Task Estimate_FirstCountsBesideWritesAndUndo_ShouldBeRightAfterMaintenanceAsync()
    {
        // Arrange: every name has one posting and no count.
        const int count = 600;
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        for (int i = 0; i < count; i += 50)
        {
            await GraphStatements.RunAsync(session, "INSERT (" + string.Concat(Enumerable.Range(i, 50).Select(number => $":L{number}")) + ")");
        }
        int current = -1;
        var reader = Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < count; i++)
            {
                while (Volatile.Read(ref current) < i) { Thread.SpinWait(1); }
                // Spread the first question over the transaction, which takes some ten microseconds.
                Thread.SpinWait(i * 37 % 1_500);
                database.Store.EstimateLabelCount($"L{i}");
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // Act
        for (int i = 0; i < count; i++)
        {
            await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
            await GraphStatements.RunAsync(session, $"INSERT (:L{i})");
            Volatile.Write(ref current, i);
            if (i % 4 == 0) { await transaction.CommitAsync(CancellationToken.None); }
            else { await transaction.RollbackAsync(CancellationToken.None); }
        }
        await reader;
        Refresh(database);

        // Assert
        for (int i = 0; i < count; i++) { database.Store.EstimateLabelCount($"L{i}").ShouldBe(i % 4 == 0 ? 2 : 1, $"Label L{i}"); }
    }

    private static ValueTask InsertNodesAsync(GraphDatabaseSession session, int first, int last)
        => GraphStatements.RunAsync(session, $"FOR x IN [{string.Join(',', Enumerable.Range(first, last - first + 1))}] INSERT (:N {{k:x}})");

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_UndoBatchApplied")]
    private static extern void SetBatchObserver(RecordSpaceVersionStore store, Action? observer);
}
