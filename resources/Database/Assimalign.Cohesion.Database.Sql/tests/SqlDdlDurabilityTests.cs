using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlDdlDurabilityTests
{
    private const string Heap = "CREATE TABLE items(v INT)";
    private const string Primary = "CREATE TABLE items(v INT PRIMARY KEY)";
    private const string Index = "CREATE INDEX ix ON items(v)";

    [Theory(DisplayName = "Cohesion Test [Sql] - DDL waits at each required journal boundary")]
    [InlineData(Heap, 0, 1)]
    [InlineData(Primary, 0, 3)]
    [InlineData(Index, 0, 3)]
    [InlineData(Index, 3, 3)]
    [InlineData(Index, 130, 3)]
    [InlineData("DROP TABLE items", 0, 1)]
    [InlineData("DROP INDEX ix ON items", 0, 1)]
    [InlineData("ALTER TABLE items ADD COLUMN w INT", 0, 1)]
    [InlineData(Primary, 0, 3, StorageCommitDurability.Grouped)]
    public async Task ExecuteAsync_Ddl_ShouldFlushAtItsBoundaries(string sql, int rows, int flushes,
        StorageCommitDurability durability = StorageCommitDurability.Synchronous)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        if (sql != Primary && sql != Heap)
        {
            await CreateHeapAsync(session, rows, token);
            if (sql.StartsWith("DROP", StringComparison.Ordinal))
            {
                (await session.ExecuteAsync(Index, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
            }
        }

        // Keep retired owners behind a reader's fence until the flush count has been sampled.
        long epoch = database.TableReclamation.EnterStatement();
        try
        {
            int dataStart = storage.JournalFlushes("db");

            // Act
            (await session.ExecuteAsync(sql, cancellationToken: token)).Diagnostics.ShouldBeEmpty();

            // Assert
            (storage.JournalFlushes("db") - dataStart).ShouldBe(flushes);
        }
        finally { database.TableReclamation.ExitStatement(epoch); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - CREATE recovers a complete tree or reclaims the reserved owner at each durable prefix")]
    [InlineData(Primary, 0, false)]
    [InlineData(Primary, 0, true)]
    [InlineData(Index, 0, false)]
    [InlineData(Index, 130, false)]
    [InlineData(Index, 130, true)]
    [InlineData(Index, 130, false, StorageCommitDurability.None)]
    public async Task OpenAsync_CreatePrefixes_ShouldKeepOnlyCompleteTrees(string sql, int rows, bool flushEachBracket,
        StorageCommitDurability durability = StorageCommitDurability.Synchronous)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        if (sql == Index) { await CreateHeapAsync(session, rows, token); }
        var data = database.DataStorage.WriteAheadJournal;
        long dataStart = data.DurableLsn;
        var initial = storage.CaptureDurableImages();
        var unpublished = new List<CrashCaptureSqlStorageStrategy>();
        CrashCaptureSqlStorageStrategy? publication = null;
        ulong owner = 0;
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage == "owner-reserved")
            {
                owner = database.Catalog.CaptureTableReclamations().Single().ObjectId;
            }
            else if (stage is "root-committed" or "chunk-committed")
            {
                // A different writer can make any prefix of the build durable. Also run
                // with no intervening flush, so publication must supply its own barrier.
                if (flushEachBracket)
                {
                    database.DataStorage.EnsureCommitDurable(database.DataStorage.WriteAheadJournal.LastLsn);
                }
            }
            else { return; }
            unpublished.Add(storage.CaptureDurableImages());
        };
        // Capture publication before the statement's later data commit can mask a missing root.
        SqlPlanExecutor.AfterSelfCommit = () => publication = storage.CaptureDurableImages();

        // Act
        try { (await session.ExecuteAsync(sql, cancellationToken: token)).Diagnostics.ShouldBeEmpty(); }
        finally
        {
            SqlPlanExecutor.IndexBuildBoundary = null;
            SqlPlanExecutor.AfterSelfCommit = null;
        }

        // Assert
        // The simulated file handle also counts drains. Check the journal positions
        // directly to distinguish process persistence from power-loss durability.
        if (durability == StorageCommitDurability.None)
        {
            data.WrittenLsn.ShouldBe(data.LastLsn);
            data.DurableLsn.ShouldBe(dataStart);
        }
        unpublished.Count.ShouldBe(rows == 0 ? 2 : 5);
        owner.ShouldBeGreaterThan(0UL);
        await VerifyCreateAsync(initial, sql, rows, 0, published: false, token);
        foreach (var image in unpublished)
        {
            await VerifyCreateAsync(image, sql, rows, owner, published: false, token);
        }
        await VerifyCreateAsync(publication.ShouldNotBeNull(), sql, rows, owner, published: true, token);
        await VerifyCreateAsync(storage.CaptureDurableImages(), sql, rows, owner, published: true, token);
    }

    private static async Task VerifyCreateAsync(CrashCaptureSqlStorageStrategy image, string sql, int rows, ulong owner,
        bool published, CancellationToken token)
    {
        await using var engine = CreateEngine(image);
        var database = await engine.OpenDatabaseAsync("db", token);
        await ReclamationWait.WaitDoneAsync(database, [], token);
        database.Catalog.NextReservedIdentity.ShouldBeGreaterThan(owner);
        if (!published)
        {
            database.Catalog.TryGetTable("dbo", "items", out var heap).ShouldBe(sql == Index);
            if (heap is not null) { database.Catalog.GetIndexes(heap.ObjectId).ShouldBeEmpty(); }
            database.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            database.IndexManager.ExportRegistrations().ShouldBeEmpty();
            SqlTableReclamationTests.AssertPageAccounting(database, owner == 0 ? null : owner);
            await using var retry = await database.CreateSessionAsync(token);
            (await retry.ExecuteAsync(sql, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
        }

        database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        var index = database.Catalog.GetIndexes(table.ObjectId).Single();
        index.IsPrimaryKey.ShouldBe(sql == Primary);
        var registration = database.Catalog.GetIndexRegistrations().Single();
        registration.ObjectId.ShouldBe(table.ObjectId);
        registration.Definition.Name.ShouldBe(index.Name);
        ulong actualOwner = database.IndexManager.PageOwner(registration);
        if (published) { actualOwner.ShouldBe(owner); }
        else { actualOwner.ShouldBeGreaterThan(owner); }
        database.DataStorage.GetOwnerIndexPages(actualOwner).ShouldContain((PageId)registration.RootPageId);
        SqlTableReclamationTests.AssertPageAccounting(database);
        await ReclamationWait.ReadSurvivingTreeAsync(database, registration, rows, token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A canceled CREATE leaves only the reserved identity and generation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_CancelAfterReservation_ShouldKeepIdentityGap(bool observeGeneration)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        ulong generation = database.Catalog.DdlGeneration;
        ulong next = database.Catalog.NextReservedIdentity;
        var blocker = await database.Coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        await database.Coordinator.LockManager.AcquireAsync(blocker.Sequence, LockResource.Object(next), LockMode.Exclusive, token);
        CrashCaptureSqlStorageStrategy interrupted;
        try
        {
            // Act. The new table lock follows reservation and precedes the first tree owner.
            var create = session.ExecuteAsync(Primary, cancellationToken: cancel.Token).AsTask();
            while (database.Catalog.NextReservedIdentity == next) { await Task.Delay(1, token); }
            database.Catalog.Tables.ShouldBeEmpty();
            var journal = SqlTestCatalog.Storage(database).WriteAheadJournal;
            journal.DurableLsn.ShouldBeLessThan(journal.LastLsn);
            if (observeGeneration)
            {
                database.Catalog.DdlGeneration.ShouldBe(generation + 1);
                journal.DurableLsn.ShouldBe(journal.LastLsn);
            }
            interrupted = storage.CaptureDurableImages();
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(async () => await create);
        }
        finally { await database.Coordinator.RollbackAsync(blocker, token); }

        // Assert. Before cancellation, a crash can lose the counter alone. After
        // cancellation returns the identity gap must survive even without a reader.
        var canceled = storage.CaptureDurableImages();
        database.Catalog.NextReservedIdentity.ShouldBe(next + 1);
        database.Catalog.DdlGeneration.ShouldBe(generation + 1);
        database.Catalog.Tables.ShouldBeEmpty();
        foreach (var (image, gap) in new[] { (interrupted, observeGeneration ? 1UL : 0UL), (canceled, 1UL) })
        {
            await using var recovered = CreateEngine(image);
            var current = await recovered.OpenDatabaseAsync("db", token);
            current.Catalog.NextReservedIdentity.ShouldBe(next + gap);
            current.Catalog.DdlGeneration.ShouldBe(generation + gap);
            current.Catalog.Tables.ShouldBeEmpty();
            current.Catalog.GetIndexRegistrations().ShouldBeEmpty();
            current.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
            SqlTableReclamationTests.AssertPageAccounting(current);
            await using var retry = await current.CreateSessionAsync(token);
            (await retry.ExecuteAsync(Primary, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
            current.Catalog.Tables.Single().ObjectId.ShouldBe(next + gap);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Public table reservation returns a durable identity without a following publication")]
    public async Task ReserveTableAsync_PublicReservation_ShouldSurviveCrash()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);

        // Act
        var reserved = await database.Catalog.ReserveTableAsync("dbo", "items",
            [new SqlCatalogColumn("v", new DatabaseTypeInfo(DatabaseType.Int32))], [], [],
            DatabaseObjectOwner.Adhoc, null, token);
        await using var recovered = CreateEngine(storage.CaptureDurableImages());
        var current = await recovered.OpenDatabaseAsync("db", token);

        // Assert
        current.Catalog.NextReservedIdentity.ShouldBe(reserved.ObjectId + 1);
        current.Catalog.Tables.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A failed grouped reservation or publication wait fences the database")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_GroupedBuildWaitFails_ShouldFenceDatabase(bool afterRoot)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(StorageCommitDurability.Grouped);
        await using var engine = CreateEngine(storage);
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        bool committedRoot = false;
        void FailConfirmation()
        {
            // Keep the publication record to prove that recovery also sees the root.
            if (afterRoot) { database.DataStorage.FlushPendingCommits(); }
            throw new InvalidOperationException("Injected build wait failure");
        }
        if (!afterRoot) { database.DataStorage.OnCommitPending = FailConfirmation; }
        SqlPlanExecutor.IndexBuildBoundary = (stage, _, _) =>
        {
            if (stage != "root-committed") { return; }
            committedRoot = true;
            database.DataStorage.OnCommitPending = FailConfirmation;
        };

        // Act
        try
        {
            await Should.ThrowAsync<DatabaseTransactionCommitUnconfirmedException>(async () =>
                await session.ExecuteAsync(Primary, cancellationToken: token));
        }
        finally { SqlPlanExecutor.IndexBuildBoundary = null; }

        // Assert
        committedRoot.ShouldBe(afterRoot);
        database.DataStorage.IsOffline.ShouldBeTrue();
        await using var recovered = CreateEngine(storage.CaptureDurableImages());
        var current = await recovered.OpenDatabaseAsync("db", token);
        await ReclamationWait.WaitDoneAsync(current, [], token);
        if (afterRoot)
        {
            current.Catalog.Tables.ShouldHaveSingleItem().Name.ShouldBe("items");
            await ReclamationWait.ReadSurvivingTreeAsync(current,
                current.Catalog.GetIndexRegistrations().ShouldHaveSingleItem(), 0, token);
        }
        else { current.Catalog.Tables.ShouldBeEmpty(); }
        SqlTableReclamationTests.AssertPageAccounting(current);
    }

    private static SqlDatabaseEngine CreateEngine(CrashCaptureSqlStorageStrategy storage)
        => SqlDatabaseEngine.Create("ddl", new()
        {
            StorageStrategy = storage,
            Durability = storage.Durability,
            PageWriteBackInterval = TimeSpan.FromHours(1)
        });

    private static async Task CreateHeapAsync(SqlDatabaseSession session, int rows, CancellationToken token)
    {
        (await session.ExecuteAsync(Heap, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
        if (rows > 0)
        {
            string values = string.Join(",", Enumerable.Range(1, rows).Select(i => $"({i})"));
            (await session.ExecuteAsync($"INSERT INTO items VALUES {values}", cancellationToken: token)).Diagnostics.ShouldBeEmpty();
        }
    }
}
