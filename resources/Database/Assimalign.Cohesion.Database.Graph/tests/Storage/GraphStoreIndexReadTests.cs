using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Xunit;

using Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Graph.Tests;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Storage.Tests;

/// <summary>
/// The trees in memory after a read of them failed.
/// </summary>
public sealed class GraphStoreIndexReadTests
{
    private static readonly IReadOnlyDictionary<string, object?> _empty = new Dictionary<string, object?>();

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Index reads: a failed statement reports its own error, and the next use reads the trees again")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task CreateNodeAsync_StatementFails_ShouldReadTheTreesAtTheNextUse(int unreadable)
    {
        // Arrange
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        await CreateAsync(state, 1, writer);
        await state.Coordinator.CommitAsync(writer);
        int registrations = state.Registrations();
        int reads = 0;
        state.Store.AfterIndexRegistrationsCleared = () => { if (++reads <= unreadable) { throw new IOException("unreadable"); } };
        writer = await state.BeginAsync();

        // Act
        state.Store.OnLabelIndexChanged = () => throw new InvalidOperationException("statement");
        await Should.ThrowAsync<InvalidOperationException>(() => CreateAsync(state, 2, writer));
        state.Store.OnLabelIndexChanged = null;
        int readsOfTheStatement = reads;
        for (int i = 0; i < unreadable; i++)
        { Should.Throw<IOException>(() => state.Store.FindNode(1, writer.Snapshot)).Message.ShouldBe("unreadable"); }
        await CreateAsync(state, 3, writer);
        await state.Coordinator.CommitAsync(writer);

        // Assert
        readsOfTheStatement.ShouldBe(0);
        reads.ShouldBe(unreadable + 1);
        state.Registrations().ShouldBe(registrations);
        await VerifyOpenAsync(state, 1, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Index reads: a first node that fails leaves no tree when the trees cannot be read")]
    public async Task CreateNodeAsync_FirstNodeFailsAndTreesUnreadable_ShouldCreateTheTrees()
    {
        // Arrange
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        int inserts = 0;
        int reads = 0;
        state.Store.BeforeIndexRegistrationInsert = () => { if (++inserts == 3) { throw new InvalidOperationException("statement"); } };
        state.Store.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };

        // Act: the rollback has freed the pages of the trees, and memory still holds the trees.
        await Should.ThrowAsync<InvalidOperationException>(() => CreateAsync(state, 1, writer));
        state.Store.BeforeIndexRegistrationInsert = null;
        await Should.ThrowAsync<IOException>(() => CreateAsync(state, 2, writer));
        state.Store.GetNodes(null, writer.Snapshot).ShouldBeEmpty();
        await CreateAsync(state, 2, writer);
        await state.Coordinator.CommitAsync(writer);

        // Assert
        reads.ShouldBe(2);
        state.Registrations().ShouldBe(5);
        await VerifyOpenAsync(state, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Index reads: a writer that waits for a failed statement records no tree twice")]
    public async Task CreateNodeAsync_WaitsForFailedStatement_ShouldNotRecordTheTreesTwice()
    {
        // Arrange: the first writer's transaction ends, and the second one writes, before the failure returns.
        await using var state = await DirectoryImage.CreateAsync();
        var writer = await state.BeginAsync();
        await CreateAsync(state, 1, writer);
        await state.Coordinator.CommitAsync(writer);
        int registrations = state.Registrations();
        using var applying = new ManualResetEventSlim();
        using var waiting = new ManualResetEventSlim();
        using var written = new ManualResetEventSlim();
        var failing = new AsyncLocal<bool>();
        state.Store.OnLabelIndexChanged = () =>
        {
            if (!failing.Value) { return; }
            applying.Set();
            waiting.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            throw new InvalidOperationException("statement");
        };
        state.Store.AfterIndexRegistrationsCleared = () => { if (failing.Value) { written.Wait(TimeSpan.FromSeconds(30)); } };
        var failed = await state.BeginAsync();
        writer = await state.BeginAsync();

        // Act
        var first = Task.Run(async () =>
        {
            failing.Value = true;
            await Should.ThrowAsync<InvalidOperationException>(() => CreateAsync(state, 2, failed));
        });
        applying.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        var ending = Task.Run(() => state.Coordinator.RollbackAsync(failed).AsTask());
        var second = Task.Run(() => CreateAsync(state, 3, writer));
        waiting.Set();
        await ending;
        await second;
        await state.Coordinator.CommitAsync(writer);
        written.Set();
        await first;

        // Assert
        state.Registrations().ShouldBe(registrations);
        await VerifyOpenAsync(state, 1, 3);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Index reads: a published index is maintained although its first read fails")]
    [InlineData("CREATE FULLTEXT INDEX ix FOR (n:N) ON EACH [n.p]")]
    [InlineData("CREATE VECTOR INDEX ix FOR (n:N) ON n.v OPTIONS {dimension:2}")]
    public async Task CreateIndex_TreesUnreadableAfterPublication_ShouldMaintainTheIndex(string ddl)
    {
        // Arrange
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("published-read", options);
        var database = await engine.CreateDatabaseAsync("graph");
        await using var session = await database.CreateSessionAsync();
        var vector = new Dictionary<string, object?> { ["v"] = DatabaseVector.Create([1, 0]) };
        await session.ExecuteAsync("INSERT (:N {p:'a',v:$v})", vector);
        int reads = 0;
        database.Store.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };

        // Act
        await session.ExecuteAsync(ddl);
        await Should.ThrowAsync<Exception>(async () => await session.ExecuteAsync("INSERT (:N {p:'b',v:$v})", vector));
        await session.ExecuteAsync("INSERT (:N {p:'c',v:$v})", vector);

        // Assert: the index has the second node, so its removal finds an entry to take out.
        reads.ShouldBe(2);
        database.Store.HasSearchIndexes.ShouldBeTrue();
        await session.ExecuteAsync("MATCH (n:N {p:'c'}) DELETE n");
        (await GraphTextIndexTests.RowsAsync(session, "MATCH (n:N) RETURN n.p AS p")).Count.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph.Storage] - Index reads: a purge that retires a tree beside unread ones records it once")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunVersionPurgePass_TreesUnreadable_ShouldRetireTheDroppedTree(bool statementFails)
    {
        // Arrange
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("purge-read", options);
        var database = await engine.CreateDatabaseAsync("graph");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {p:'a'})");
        await session.ExecuteAsync("CREATE INDEX kept FOR (n:N) ON (n.p)");
        int registrations = CountRegistrations(database);
        await session.ExecuteAsync("CREATE INDEX old FOR (n:N) ON (n.q)");
        await session.ExecuteAsync("DROP INDEX old");
        int reads = 0;
        database.Store.AfterIndexRegistrationsCleared = () => { if (++reads == 1) { throw new IOException("unreadable"); } };

        // Act: the purge reads the trees first after a failed statement, and last after the release of one.
        if (statementFails)
        {
            var writer = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
            database.Store.OnLabelIndexChanged = () => throw new InvalidOperationException("statement");
            await Should.ThrowAsync<InvalidOperationException>(async () =>
                await database.Store.CreateNodeAsync(new(1_000, ["N"], _empty), TestLabelIds.All, writer));
            database.Store.OnLabelIndexChanged = null;
            await database.Coordinator.CommitAsync(writer);
        }
        for (int pass = 0; pass < 8 && reads == 0; pass++)
        {
            try { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }
            catch (IOException error) { error.Message.ShouldBe("unreadable"); }
        }
        await session.ExecuteAsync("INSERT (:N {p:'b'})");
        for (int pass = 0; pass < 8; pass++) { database.Coordinator.RunVersionPurgePass(CancellationToken.None); }

        // Assert
        reads.ShouldBeGreaterThan(1);
        CountRegistrations(database).ShouldBe(registrations);
        await session.DisposeAsync();
        await database.DisposeAsync();
        var opened = await engine.OpenDatabaseAsync("graph");
        await using var reader = await opened.CreateSessionAsync();
        (await GraphTextIndexTests.RowsAsync(reader, "MATCH (n:N) RETURN n.p AS p")).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Graph.Storage] - Index reads: a retirement that cannot read the trees afterwards records the tree once")]
    public async Task Reclaim_TreesUnreadable_ShouldNotRecordTheTreeAgain()
    {
        // Arrange: another writer holds a page of the dropped tree, so its release stops after the
        // retirement has marked the tree. The read after it fails too.
        var options = GraphTextIndexTests.Quiet();
        options.StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = GraphDatabaseEngine.Create("retirement-read", options);
        var database = await engine.CreateDatabaseAsync("graph");
        var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:N {p:'a'})");
        await session.ExecuteAsync("CREATE INDEX kept FOR (n:N) ON (n.p)");
        int registrations = CountRegistrations(database);
        await session.ExecuteAsync("CREATE INDEX old FOR (n:N) ON (n.q)");
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot);
        ulong old = database.Store.GetIndexIdentities(context.Snapshot).Max(index => index.Id);
        await database.Coordinator.RollbackAsync(context);
        await session.ExecuteAsync("DROP INDEX old");
        database.Store.AfterIndexRegistrationsCleared = () => throw new IOException("unreadable");
        using (var holder = database.DataStorage.BeginTransaction())
        {
            using (database.DataStorage.OpenPageForWrite(holder, database.DataStorage.GetOwnerIndexPages(old).First())) { }
            Should.Throw<IOException>(() => database.Coordinator.RunVersionPurgePass(CancellationToken.None)).Message.ShouldBe("unreadable");
        }
        database.Store.AfterIndexRegistrationsCleared = null;

        // Act: the worker continues the retirement before any other use of a tree.
        for (int pass = 0; pass < 8; pass++) { database.Store.Reclaim(CancellationToken.None); }

        // Assert
        CountRegistrations(database).ShouldBe(registrations);
        await session.DisposeAsync();
        await database.DisposeAsync();
        var opened = await engine.OpenDatabaseAsync("graph");
        await using var reader = await opened.CreateSessionAsync();
        (await GraphTextIndexTests.RowsAsync(reader, "MATCH (n:N) RETURN n.p AS p")).Count.ShouldBe(1);
    }

    private static async Task CreateAsync(DirectoryImage state, ulong id, TransactionContext writer)
        => await state.Store.CreateNodeAsync(new(id, ["N"], _empty), TestLabelIds.All, writer);

    private static int CountRegistrations(GraphDatabase database)
    {
        int count = 0;
        using var registrations = database.DataStorage.GetUnitIterator(1);
        while (registrations.MoveNext()) { count++; }
        return count;
    }

    // Opens a copy of the files as they are now, as after a crash.
    private static async Task VerifyOpenAsync(DirectoryImage state, params ulong[] expected)
    {
        await state.ReopenAsync();
        var reader = await state.BeginAsync();
        state.Store.GetNodes(null, reader.Snapshot).Select(node => node.Id).Order().ShouldBe(expected);
        state.VerifyDirectory();
    }
}
