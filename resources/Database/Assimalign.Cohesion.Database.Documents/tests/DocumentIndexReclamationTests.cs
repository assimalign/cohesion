using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection(nameof(DocumentDatabaseEventSourceCollection))]
public sealed class DocumentIndexReclamationTests
{
    private const string drop = "DROP INDEX ix ON items";
    private static readonly TimeSpan _interval = TimeSpan.FromHours(1);

    [Fact(DisplayName = "Cohesion Test [Documents] - One full pass starts a bounded release of a large index")]
    public async Task IndexReclamationStarted_LargeIndex_ShouldReportOneRoundAndEveryBatch()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var clock = new ManualTimeProvider();
        await using var engine = CreateEngine(clock);
        var database = await engine.CreateDatabaseAsync("source", guard.Token);
        ulong owner = await CreateIndexAsync(database, guard.Token, large: true);
        int pages = database.DataStorage.GetOwnerIndexPageCount(owner);
        pages.ShouldBeGreaterThan(200);
        await DropAsync(database, guard.Token);
        using var events = Listen();
        var worker = engine.Workers.OfType<DocumentVersionPurgeWorker>().Single();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int passes = 0, batches = 0, firstVisit = -1;
        worker.BeforeFullPass = _ => passes++;
        worker.AfterDatabase = (_, _) =>
        {
            Interlocked.CompareExchange(ref firstVisit, batches, -1);
            if (!database.Catalog.Retirement.HasWork) { released.TrySetResult(); }
        };
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-batch") { batches++; }
        };

        // Act
        clock.Advance(_interval);
        engine.UndoDeferredSignal.Set();
        await released.Task.WaitAsync(guard.Token);

        // Assert
        passes.ShouldBe(1);
        firstVisit.ShouldBe(1, "the full visit releases one batch");
        batches.ShouldBe((pages + 63) / 64);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        var start = events.Events.Where(e => e.EventId == 19).ShouldHaveSingleItem();
        start.EventName.ShouldBe("IndexReclamationStarted");
        start.Level.ShouldBe(EventLevel.Informational);
        start.PayloadNames!.ShouldBe(["database", "objectId"]);
        start.Payload!.ShouldBe<object?>(["source", (long)owner]);
        var counts = events.Events.Where(e => e.EventId == 17).Select(e =>
        {
            e.Payload![1].ShouldBe((long)owner);
            return (int)e.Payload[2]!;
        }).ToArray();
        counts.Length.ShouldBe(batches);
        counts.ShouldAllBe(count => count > 0 && count <= 64);
        counts.Sum().ShouldBe(pages);
        AssertCompleted(events, owner, counts.Sum());
        events.Events.ShouldNotContain(e => e.EventId == 0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One full pass releases more trees than a batch may inspect")]
    public async Task Reclaim_ManyDroppedTrees_ShouldReleaseEveryTreeInOneRound()
    {
        // Arrange
        const int trees = 71;
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        var clock = new ManualTimeProvider();
        await using var engine = CreateEngine(clock);
        var database = await engine.CreateDatabaseAsync("source", token);
        await using (var session = await database.CreateSessionAsync(token))
        {
            await session.CreateCollectionAsync("items", token);
            await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{v:1})", cancellationToken: token);
            for (int i = 0; i < trees; i++)
            {
                await session.ExecuteAsync($"CREATE INDEX ix{i} ON items(v)", cancellationToken: token);
            }
            for (int i = 0; i < trees; i++)
            {
                await session.ExecuteAsync($"DROP INDEX ix{i} ON items", cancellationToken: token);
            }
        }
        using var events = Listen();
        int passes = 0, checks = 0, firstVisit = -1;
        database.Catalog.ReclamationCheckpointDue = () => { checks++; return false; };
        var worker = engine.Workers.OfType<DocumentVersionPurgeWorker>().Single();
        worker.BeforeFullPass = _ => passes++;
        worker.AfterDatabase = (_, _) => Interlocked.CompareExchange(ref firstVisit, checks, -1);

        // Act
        clock.Advance(_interval);
        CheckpointPace.RunSettled(worker, token);
        Drain(worker, database, token);

        // Assert
        passes.ShouldBe(1);
        firstVisit.ShouldBe(64, "the first batch may inspect only 64 trees");
        checks.ShouldBe(trees);
        events.Events.Count(e => e.EventId == 19).ShouldBe(trees);
        events.Events.Count(e => e.EventId == 20).ShouldBe(trees);
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A pinned tree sleeps until the next full pass")]
    public async Task Reclaim_PinnedSnapshot_ShouldEndRoundWithoutEvents()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine(new ManualTimeProvider());
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong owner = await CreateIndexAsync(database, token);
        var pin = await database.Coordinator.BeginSnapshotPinAsync(token);
        await DropAsync(database, token);
        using var events = Listen();
        int batches = 0;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-batch") { batches++; }
        };

        // Act
        database.Coordinator.RunVersionPurgePass(token);
        await database.Coordinator.RollbackAsync(pin, token);

        // Assert
        database.Catalog.Retirement.HasWork.ShouldBeFalse();
        batches.ShouldBe(0);
        events.Events.ShouldNotContain(e => e.EventId == 17 || e.EventId >= 19);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(0);
        database.Coordinator.RunVersionPurgePass(token);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        batches.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A checkpoint postpones the second batch without ending the round")]
    public async Task Reclaim_CheckpointDue_ShouldContinueAfterCheckpoint()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        var clock = new ManualTimeProvider();
        await using var engine = CreateEngine(clock);
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong owner = await CreateIndexAsync(database, token, large: true);
        await DropAsync(database, token);
        var worker = engine.Workers.OfType<DocumentVersionPurgeWorker>().Single();
        int passes = 0, checks = 0, batches = 0;
        worker.BeforeFullPass = _ => passes++;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-batch") { batches++; }
        };
        bool due = true;
        database.Catalog.ReclamationCheckpointDue = () => ++checks > 1 && Volatile.Read(ref due);

        // Act
        clock.Advance(_interval);
        CheckpointPace.RunSettled(worker, token);
        CheckpointPace.RunSettled(worker, token);
        int before = batches;
        int checkedBefore = checks;
        database.Coordinator.Checkpoint(token);
        Volatile.Write(ref due, false);
        Drain(worker, database, token);

        // Assert
        before.ShouldBe(1);
        checkedBefore.ShouldBeGreaterThanOrEqualTo(2);
        passes.ShouldBe(1);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A failed second batch backs off and keeps the total across retries")]
    public async Task IndexReclamationFailed_SecondBatch_ShouldRetryAfterBackoff()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        var clock = new ManualTimeProvider();
        await using var engine = CreateEngine(clock);
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong owner = await CreateIndexAsync(database, token, large: true);
        int pages = database.DataStorage.GetOwnerIndexPageCount(owner);
        await DropAsync(database, token);
        using var events = Listen();
        var worker = engine.Workers.OfType<DocumentVersionPurgeWorker>().Single();
        int passes = 0, attempts = 0;
        worker.BeforeFullPass = _ => passes++;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-pages" && ++attempts == 2) { throw new InvalidOperationException("second batch"); }
        };

        // Act
        clock.Advance(_interval);
        CheckpointPace.RunSettled(worker, token);
        CheckpointPace.RunSettled(worker, token);
        CheckpointPace.RunSettled(worker, token);
        int beforeRetry = attempts;
        clock.Advance(DatabaseEngineWorker.FailureBackoff);
        Drain(worker, database, token);

        // Assert
        beforeRetry.ShouldBe(2);
        passes.ShouldBe(2);
        var failure = events.Events.Where(e => e.EventId == 21).ShouldHaveSingleItem();
        failure.EventName.ShouldBe("IndexReclamationFailed");
        failure.Level.ShouldBe(EventLevel.Warning);
        failure.PayloadNames!.ShouldBe(["database", "objectId", "exceptionType", "exceptionMessage"]);
        failure.Payload!.ShouldBe<object?>(["source", (long)owner, typeof(InvalidOperationException).FullName, "second batch"]);
        events.Events.Count(e => e.EventId == 19).ShouldBe(1);
        events.Events.Where(e => e.EventId == 17).Sum(e => (int)e.Payload![2]!).ShouldBe(pages);
        AssertCompleted(events, owner, pages);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A tree that keeps failing goes behind the other release")]
    public async Task Reclaim_FirstTreeFails_ShouldFinishSecondTree()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine(new ManualTimeProvider());
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong first = await CreateIndexAsync(database, token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE INDEX other_ix ON items(q)", cancellationToken: token);
        ulong second = await OwnerAsync(database, "other_ix", token);
        await DropAsync(database, token);
        await session.ExecuteAsync("DROP INDEX other_ix ON items", cancellationToken: token);
        using var events = Listen();
        int attempts = 0;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-pages" && ++attempts != 2) { throw new InvalidOperationException("first tree"); }
        };

        // Act
        Should.Throw<InvalidOperationException>(() => database.Coordinator.RunVersionPurgePass(token));
        Should.Throw<InvalidOperationException>(() => database.Coordinator.RunVersionPurgePass(token));

        // Assert
        database.DataStorage.GetOwnerIndexPageCount(first).ShouldBeGreaterThan(0);
        database.DataStorage.GetOwnerIndexPageCount(second).ShouldBe(0);
        events.Events.Where(e => e.EventId == 21).Select(e => e.Payload![1]).ShouldBe<object?>([(long)first, (long)first]);
        events.Events.Where(e => e.EventId == 20).ShouldHaveSingleItem().Payload![1].ShouldBe((long)second);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Page contention keeps the release pending without a failure event")]
    public async Task Reclaim_LockedPage_ShouldFinishAfterUnlock()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        var clock = new ManualTimeProvider();
        await using var engine = CreateEngine(clock);
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong owner = await CreateIndexAsync(database, token);
        var page = database.DataStorage.GetOwnerIndexPages(owner).First();
        await DropAsync(database, token);
        using var events = Listen();
        var worker = engine.Workers.OfType<DocumentVersionPurgeWorker>().Single();
        int passes = 0;
        worker.BeforeFullPass = _ => passes++;

        // Act
        using (var holder = database.DataStorage.BeginTransaction())
        {
            using (database.DataStorage.OpenPageForWrite(holder, page)) { }
            clock.Advance(_interval);
            CheckpointPace.RunSettled(worker, token);
            database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBeGreaterThan(0);
        }
        CheckpointPace.RunSettled(worker, token);

        // Assert
        passes.ShouldBe(1);
        database.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0, "page contention needs no full retry");
        events.Events.ShouldNotContain(e => e.EventId == 21);
        events.Events.Count(e => e.EventId == 19).ShouldBe(1);
        events.Events.Count(e => e.EventId == 20).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Recovery repeats the unflushed release and frees all pages")]
    public async Task IndexReclamationCompleted_LostBatch_ShouldCountOnlyRecoveredWork()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = guard.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true) { LoseUnconfirmedJournalOnReopen = true };
        await using var engine = CreateEngine(new ManualTimeProvider(), strategy);
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong owner = await CreateIndexAsync(database, token, large: true);
        int pages = database.DataStorage.GetOwnerIndexPageCount(owner);
        await DropAsync(database, token);
        database.Coordinator.Checkpoint(token);
        var journal = database.DataStorage.WriteAheadJournal;
        bool pending = false;
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-batch")
            {
                pending = journal.DurableLsn < journal.LastLsn;
                strategy.CopyDatabase("source", "image");
            }
        };

        // Act
        database.Coordinator.RunVersionPurgePass(token);
        var image = await engine.OpenDatabaseAsync("image", token);
        int recovered = image.DataStorage.GetOwnerIndexPageCount(owner);
        using var events = Listen();
        image.Coordinator.RunVersionPurgePass(token);
        for (int i = 0; i < pages && image.Catalog.Retirement.HasWork; i++) { image.Catalog.Reclaim(token); }

        // Assert
        pending.ShouldBeTrue();
        recovered.ShouldBe(pages);
        image.DataStorage.GetOwnerIndexPageCount(owner).ShouldBe(0);
        AssertCompleted(events, owner, pages);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A vector index reports each of its two physical owners")]
    public async Task Reclaim_VectorIndex_ShouldReportBothTrees()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        await using var engine = CreateEngine(new ManualTimeProvider());
        var database = await engine.CreateDatabaseAsync("source", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.CreateCollectionAsync("items", token);
        await session.ExecuteAsync("INSERT INTO items (KEY,VALUE) VALUES ('a',{v:[1,0]}),('b',{v:null})", cancellationToken: token);
        await session.ExecuteAsync("CREATE VECTOR INDEX ix ON items (v VECTOR) WITH {\"dimension\":2}", cancellationToken: token);
        var owners = database.DataStorage.GetIndexOwners(0).Select(item => unchecked((long)item.OwnerId)).Order().ToArray();
        owners.Length.ShouldBe(2);
        await DropAsync(database, token);
        using var events = Listen();

        // Act
        database.Coordinator.RunVersionPurgePass(token);

        // Assert
        foreach (int id in new[] { 17, 19, 20 })
        {
            events.Events.Where(e => e.EventId == id).Select(e => (long)e.Payload![1]!).Order().ShouldBe(owners);
        }
        database.DataStorage.GetIndexOwners(0).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - A recovered empty receipt completes with zero pages")]
    public async Task IndexReclamationCompleted_OnlyReceiptSurvived_ShouldReportZeroPages()
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = guard.Token;
        var strategy = new FaultInjectingJournalStorageStrategy(durable: true);
        await using var engine = CreateEngine(new ManualTimeProvider(), strategy);
        var database = await engine.CreateDatabaseAsync("source", token);
        ulong owner = await CreateIndexAsync(database, token);
        await DropAsync(database, token);
        database.Catalog.AfterIndexRetirementMutation = stage =>
        {
            if (stage == "reclaim-batch")
            {
                database.DataStorage.WriteAheadJournal.Flush(forceDurable: true);
                strategy.CopyDatabase("source", "image");
            }
        };
        database.Coordinator.RunVersionPurgePass(token);
        var image = await engine.OpenDatabaseAsync("image", token);
        using var events = Listen();

        // Act
        image.Coordinator.RunVersionPurgePass(token);

        // Assert
        events.Events.ShouldNotContain(e => e.EventId == 17);
        AssertCompleted(events, owner, 0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Disabled reclamation events allocate nothing")]
    public async Task IndexReclamation_NoListener_ShouldAllocateNothing()
    {
        // Arrange
        await using var engine = CreateEngine(new ManualTimeProvider());
        var database = await engine.CreateDatabaseAsync("source", CancellationToken.None);
        var failure = new AggregateException(new InvalidOperationException("failure"));
        var log = DocumentDatabaseEventSource.Log;
        log.IsEnabled().ShouldBeFalse();
        void Write()
        {
            log.IndexReclamationStarted(database.DataStorage, 42);
            log.IndexReclamationFailed(database.DataStorage, 42, failure);
            log.IndexReclamationCompleted(database.DataStorage, 42, 64);
        }
        Write();

        // Act
        long allocated = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Write();
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Assert
        allocated.ShouldBe(0);
    }

    private static void AssertCompleted(EventSourceRecorder events, ulong owner, int pages)
    {
        var completed = events.Events.Where(e => e.EventId == 20).ShouldHaveSingleItem();
        completed.EventName.ShouldBe("IndexReclamationCompleted");
        completed.Level.ShouldBe(EventLevel.Informational);
        completed.PayloadNames!.ShouldBe(["database", "objectId", "pages"]);
        completed.Payload!.ShouldBe<object?>(["source", (long)owner, (long)pages]);
        events.Events.ShouldNotContain(e => e.EventId == 0);
    }

    private static EventSourceRecorder Listen() => new(DocumentDatabaseEventSource.Log, EventLevel.Informational);

    private static DocumentDatabaseEngine CreateEngine(ManualTimeProvider clock, FaultInjectingJournalStorageStrategy? strategy = null)
        => DocumentDatabaseEngine.Create("reclamation", new()
        {
            TimeProvider = clock,
            MaintenanceInterval = _interval,
            CheckpointInterval = _interval,
            PageWriteBackInterval = _interval,
            StorageStrategy = strategy
        });

    private static void Drain(DocumentVersionPurgeWorker worker, DocumentDatabase database, CancellationToken token)
    {
        for (int i = 0; i < 32 && database.Catalog.Retirement.HasWork; i++)
        {
            CheckpointPace.RunSettled(worker, token);
        }
        database.Catalog.Retirement.HasWork.ShouldBeFalse();
    }

    private static async Task DropAsync(DocumentDatabase database, CancellationToken token)
    {
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync(drop, cancellationToken: token);
    }

    private static async Task<ulong> CreateIndexAsync(DocumentDatabase database, CancellationToken token, bool large = false)
    {
        await using var session = await database.CreateSessionAsync(token);
        var collection = await session.CreateCollectionAsync("items", token);
        int rows = large ? 1800 : 1;
        string prefix = new('x', 300);
        for (int i = 0; i < rows; i++)
        {
            var json = Encoding.UTF8.GetBytes($"{{\"v\":\"{prefix}{i:D4}\"}}");
            await collection.PutAsync(session, i.ToString(), json, cancellationToken: token);
        }
        await session.ExecuteAsync("CREATE INDEX ix ON items(v)", cancellationToken: token);
        return await OwnerAsync(database, "ix", token);
    }

    private static async Task<ulong> OwnerAsync(DocumentDatabase database, string name, CancellationToken token)
    {
        var pin = await database.Coordinator.BeginSnapshotPinAsync(token);
        try
        {
            var collection = database.Catalog.FindCollection("items", pin.Snapshot)!.Value;
            return database.Catalog.GetIndexes(collection.Id, pin.Snapshot).Single(index => index.Name == name).ObjectId;
        }
        finally { await database.Coordinator.RollbackAsync(pin, token); }
    }
}
