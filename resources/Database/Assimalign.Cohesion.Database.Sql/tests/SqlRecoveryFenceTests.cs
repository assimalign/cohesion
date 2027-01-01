using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// A stopped recovery keeps its classification journal until both row and index scrub finish.
/// </summary>
public sealed class SqlRecoveryFenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;

    /// <inheritdoc />
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Recovery: a failed row scrub, index purge or first fence retains the writer evidence")]
    [InlineData("scrub")]
    [InlineData("purge")]
    [InlineData("fence")]
    public async Task OpenDatabaseAsync_InterruptedRecovery_ShouldRetainWriterEvidenceForRetryAsync(string fault)
    {
        // Arrange
        var token = TestTimeout.Token();
        var (writer, heap, leaf, records) = await CaptureCrashAsync(token);
        string journal = Path.Combine(_root, "sales", "sql.log");
        // Recovery may reuse all bytes after the last verified frame.
        byte[] image = File.ReadAllBytes(journal);
        byte[] evidence = image[..checked((int)JournalFrames.UsedLength(image))];
        evidence.ShouldNotBeEmpty();
        var lastFault = new InvalidOperationException("Recovery stopped.");
        InvalidOperationException injected = fault == "fence" ? new UnreadablePurgeException(lastFault) : lastFault;
        SqlStorage? attempted = null;
        await using var engine = SqlDatabaseEngine.Create("recover", new() { RootPath = _root });
        engine.BeforeProvisioning = database =>
        {
            attempted = database.DataStorage;
            PagePinnedForWrite(attempted) = page =>
            {
                if ((long)page == (fault == "scrub" ? heap : leaf)) { throw injected; }
            };
        };

        // Act
        var failure = await Should.ThrowAsync<InvalidOperationException>(async () => await engine.OpenDatabaseAsync("sales", token));
        engine.BeforeProvisioning = null;

        // Assert: only a completed scrub bracket may follow the captured evidence.
        failure.ShouldBeSameAs(lastFault);
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        engine.GetInstanceSnapshot().ShouldBeEmpty();
        engine.GetStorageSnapshot().ShouldBeEmpty();
        byte[] retained = File.ReadAllBytes(journal);
        retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
        JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.Checkpoint).ShouldBeFalse();
        JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.CommitTransaction).ShouldBe(fault != "scrub");
        var offline = attempted.ShouldNotBeNull().OfflineError.ShouldNotBeNull();
        offline.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
        offline.InnerException.ShouldBeSameAs(failure);
        offline.Message.ShouldContain("Database 'sales' could not finish opening during recovery or the checks that follow it.", Case.Sensitive);
        attempted.Data.CanRead.ShouldBeFalse();
        await using (var binding = new TransactionCoordinator(attempted, attempted.WriteAheadJournal, new SqlTransactionRecordSpace(attempted))) { }

        var reopened = await engine.OpenDatabaseAsync("sales", token);
        await AssertRecoveredAsync(reopened, writer, leaf, records, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Recovery: two failed fences leave the journal and handles intact")]
    public async Task OpenDatabaseAsync_BothRecoveryFencesFail_ShouldLeaveStorageOpenForSafeCleanupAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        var (writer, _, leaf, records) = await CaptureCrashAsync(token);
        string journal = Path.Combine(_root, "sales", "sql.log");
        // Recovery may reuse all bytes after the last verified frame.
        byte[] image = File.ReadAllBytes(journal);
        byte[] evidence = image[..checked((int)JournalFrames.UsedLength(image))];
        evidence.ShouldNotBeEmpty();
        var lastFault = new InvalidOperationException();
        var injected = new UnreadablePurgeException(new UnreadablePurgeException(lastFault));
        SqlDatabase? attempted = null;
        await using var engine = SqlDatabaseEngine.Create("recover", new() { RootPath = _root });
        engine.BeforeProvisioning = database =>
        {
            attempted = database;
            PagePinnedForWrite(database.DataStorage) = page =>
            {
                if ((long)page == leaf) { throw injected; }
            };
        };

        try
        {
            // Act
            var failure = await Should.ThrowAsync<InvalidOperationException>(async () => await engine.OpenDatabaseAsync("sales", token));

            // Assert
            failure.ShouldBeSameAs(lastFault);
            engine.TryGetDatabase("sales", out _).ShouldBeFalse();
            engine.GetInstanceSnapshot().ShouldBeEmpty();
            engine.GetStorageSnapshot().ShouldBeEmpty();
            var storage = attempted.ShouldNotBeNull().DataStorage;
            storage.IsOffline.ShouldBeFalse();
            storage.OfflineError.ShouldBeNull();
            storage.Data.CanRead.ShouldBeTrue();
            storage.Journal.CanRead.ShouldBeTrue();
            storage.Backup.CanRead.ShouldBeTrue();
            using var input = HeldFile.Open(journal);
            var retained = new byte[checked((int)input.Length)];
            await input.ReadExactlyAsync(retained, token);
            retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
            JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.CommitTransaction).ShouldBeTrue();
            JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.Checkpoint).ShouldBeFalse();
        }
        finally
        {
            engine.BeforeProvisioning = null;
            if (attempted is not null)
            {
                attempted.DataStorage.TakeOffline(StorageOfflineCause.RecoveryInterrupted, "Index recovery failed.", lastFault);
                await attempted.DisposeAsync();
            }
        }

        await AssertRecoveredAsync(await engine.OpenDatabaseAsync("sales", token), writer, leaf, records, token);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Coordinator setup failure releases the binding and fences only a create")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishDatabase_FailedCoordinatorSetup_ShouldReleaseBindingBeforeRecoveryAsync(bool openExisting)
    {
        // Arrange
        var token = TestTimeout.Token();
        var files = new FaultInjectingJournalSqlStorageStrategy();
        await using var engine = SqlDatabaseEngine.Create("setup", new() { StorageStrategy = files });
        if (openExisting) { await (await engine.CreateDatabaseAsync("sales", token)).DisposeAsync(); }
        var before = openExisting ? files.Capture("sales") : default;
        var previous = files.LastStorage;
        engine.EngineOptions.DeferredUndoRetryDelay = TimeSpan.Zero;

        // Act
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
        {
            if (openExisting) { await engine.OpenDatabaseAsync("sales", token); }
            else { await engine.CreateDatabaseAsync("sales", token); }
        });

        // Assert
        var storage = files.LastStorage.ShouldNotBeNull();
        storage.ShouldNotBeSameAs(previous);
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        engine.GetInstanceSnapshot().ShouldBeEmpty();
        engine.GetStorageSnapshot().ShouldBeEmpty();
        storage.Data.CanRead.ShouldBeFalse();
        storage.Journal.CanRead.ShouldBeFalse();
        storage.Backup.CanRead.ShouldBeFalse();
        // A live coordinator prevents a second binding even after the files close.
        await using var binding = new TransactionCoordinator(storage, storage.WriteAheadJournal, new SqlTransactionRecordSpace(storage));
        if (openExisting)
        {
            storage.OfflineError.ShouldBeNull();
            var after = files.Capture("sales");
            after.Data.ShouldBe(before.Data);
            after.Journal.ShouldBe(before.Journal);
            after.Backup.ShouldBe(before.Backup);
        }
        else
        {
            var offline = storage.OfflineError.ShouldNotBeNull();
            offline.Cause.ShouldBe(StorageOfflineCause.RecoveryInterrupted);
            offline.Message.ShouldContain("Creation of database 'sales' did not finish.", Case.Sensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Wiring failure closes a completed database without taking it offline")]
    public async Task PublishDatabase_FailedCheckpointWiring_ShouldReleaseCompletedDatabaseAsync()
    {
        // Arrange
        var token = TestTimeout.Token();
        await using var engine = SqlDatabaseEngine.Create("wiring", new() { RootPath = _root });
        var active = await engine.CreateDatabaseAsync("active", token);
        SqlDatabase? constructed = null;
        engine.BeforeProvisioning = database => constructed = database;
        long threshold = engine.EngineOptions.CheckpointJournalSize;
        engine.EngineOptions.CheckpointJournalSize = -1;

        // Act
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await engine.CreateDatabaseAsync("sales", token));

        // Assert
        var failed = constructed.ShouldNotBeNull();
        failed.IsClosed.ShouldBeTrue();
        var storage = failed.DataStorage;
        storage.OfflineError.ShouldBeNull();
        storage.Data.CanRead.ShouldBeFalse();
        storage.Journal.CanRead.ShouldBeFalse();
        storage.Backup.CanRead.ShouldBeFalse();
        engine.TryGetDatabase("sales", out _).ShouldBeFalse();
        engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(active.DataStorage);
        engine.GetInstanceSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(active);
        await using (var binding = new TransactionCoordinator(storage, storage.WriteAheadJournal, new SqlTransactionRecordSpace(storage))) { }
        engine.BeforeProvisioning = null;
        engine.EngineOptions.CheckpointJournalSize = threshold;
        var reopened = await engine.OpenDatabaseAsync("sales", token);
        reopened.Catalog.Namespaces.ShouldHaveSingleItem().Name.ShouldBe("dbo");
        reopened.Catalog.RecordSpaceFormatVersion.ShouldBe(SqlRowCodec.RecordSpaceFormatVersion);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Recovery: a forced size request cannot checkpoint a database during scrub or purge")]
    [InlineData("scrub")]
    [InlineData("purge")]
    public async Task OpenDatabaseAsync_SizeRequestDuringRecovery_ShouldRetainJournalUntilRecoveryCompletesAsync(string phase)
    {
        // Arrange
        var token = TestTimeout.Token();
        var (writer, heap, leaf, records) = await CaptureCrashAsync(token);
        string path = Path.Combine(_root, "sales", "sql.log");
        // Recovery may reuse all bytes after the last verified frame.
        byte[] image = File.ReadAllBytes(path);
        byte[] evidence = image[..checked((int)JournalFrames.UsedLength(image))];
        await using var engine = SqlDatabaseEngine.Create("recover", new() { RootPath = _root });
        var worker = engine.Workers.OfType<SqlCheckpointWorker>().Single();
        int requests = 0;
        engine.BeforeProvisioning = database =>
        {
            var storage = database.DataStorage;
            storage.OnCheckpointNeeded.ShouldBeNull();
            storage.CheckpointJournalSize.ShouldBe(0L);
            PagePinnedForWrite(storage) = page =>
            {
                if ((long)page != (phase == "scrub" ? heap : leaf)) { return; }
                PagePinnedForWrite(storage) = null;
                storage.CheckpointJournalSize = storage.JournalBytesSinceCheckpoint + 1;
                storage.OnCheckpointNeeded = () =>
                {
                    ++requests;
                    storage.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeTrue();
                    engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(storage);
                    engine.GetInstanceSnapshot().ShouldBeEmpty();
                    engine.CheckpointNeededSignal.Set();
                    worker.RunIteration(token).ShouldBeTrue();
                    using var input = HeldFile.Open(path);
                    var retained = new byte[checked((int)input.Length)];
                    input.ReadExactly(retained);
                    retained.AsSpan().StartsWith(evidence).ShouldBeTrue();
                    JournalFrames.Carries(retained.AsSpan(evidence.Length), JournalRecordType.Checkpoint).ShouldBeFalse();
                };
            };
        };

        // Act
        var reopened = await engine.OpenDatabaseAsync("sales", token);

        // Assert
        requests.ShouldBe(1);
        reopened.DataStorage.WriteAheadJournal.ReadAll().ShouldHaveSingleItem().Type.ShouldBe(JournalRecordType.Checkpoint);
        await AssertRecoveredAsync(reopened, writer, leaf, records, token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Recovery: owner reclamation can request a checkpoint only after transaction recovery")]
    public async Task OpenDatabaseAsync_ReclamationSizeRequest_ShouldFollowRecoveryCheckpointAsync()
    {
        // Arrange: leave pages and a committed retirement intent behind a reader fence.
        var token = TestTimeout.Token();
        var strategy = new CrashCaptureSqlStorageStrategy();
        ulong retired;
        await using (var first = SqlDatabaseEngine.Create("first", new() { StorageStrategy = strategy }))
        {
            var database = await first.CreateDatabaseAsync("sales", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE retired(id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO retired VALUES (1)", cancellationToken: token);
            retired = database.Catalog.Tables.ShouldHaveSingleItem().ObjectId;
            database.Coordinator.Checkpoint(token);
            long epoch = database.TableReclamation.EnterStatement();
            try
            {
                await session.ExecuteAsync("DROP TABLE retired", cancellationToken: token);
                database.DataStorage.GetOwnerPageCount(retired).ShouldBeGreaterThan(0);
                SqlTestCatalog.HasIntent(database, retired).ShouldBeTrue();
                strategy.WriteDurableImages("sales", Directory.CreateDirectory(Path.Combine(_root, "sales")).FullName);
            }
            finally { database.TableReclamation.ExitStatement(epoch); }
        }
        await using var engine = SqlDatabaseEngine.Create("recover", new() { RootPath = _root });
        int requests = 0;
        bool published = false;
        bool checkpointed = false;
        engine.BeforeProvisioning = database =>
        {
            var storage = database.DataStorage;
            database.TableReclamation.AfterAdmission = (owner, _) =>
            {
                if (owner != retired) { return; }
                database.TableReclamation.AfterAdmission = null;
                published = engine.IsOpen(database);
                checkpointed = storage.WriteAheadJournal.ReadAll() is [{ Type: JournalRecordType.Checkpoint }];
                var request = storage.OnCheckpointNeeded;
                storage.CheckpointJournalSize = storage.JournalBytesSinceCheckpoint + 1;
                storage.OnCheckpointNeeded = () =>
                {
                    Interlocked.Increment(ref requests);
                    storage.OnCheckpointNeeded = request;
                    request!();
                };
            };
        };

        // Act
        var recovered = await engine.OpenDatabaseAsync("sales", token);
        await ReclamationWait.DrainReclamationAsync(recovered, token);

        // Assert
        published.ShouldBeTrue();
        checkpointed.ShouldBeTrue();
        requests.ShouldBe(1);
        recovered.DataStorage.GetOwnerPageCount(retired).ShouldBe(0);
        SqlTestCatalog.HasIntent(recovered, retired).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: one storage open, one recovery and no cached I/O")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenDatabaseAsync_ColdThenCached_ShouldOpenOnceAsync(bool dirty)
    {
        // Arrange
        var token = TestTimeout.Token();
        var source = new CrashCaptureSqlStorageStrategy();
        CrashCaptureSqlStorageStrategy snapshot;
        await using (var first = SqlDatabaseEngine.Create("first", new() { StorageStrategy = source }))
        {
            var database = await first.CreateDatabaseAsync("sales", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE orders (id INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO orders VALUES (1)", cancellationToken: token);
            if (!dirty) { database.Coordinator.Checkpoint(token); }
            snapshot = source.CaptureDurableImages();
        }
        int headers = 0;
        int writes = 0;
        int reads = 0;
        snapshot.OpeningDataRead = (offset, count) =>
        {
            ++reads;
            // A storage open reads the two halves of page zero. The generation
            // check reads only the individual slots and cannot satisfy this probe.
            if (offset == 0 && count == Page.Size / 2) { ++headers; }
        };
        snapshot.WriteStarting = () => ++writes;
        var before = snapshot.GetDurableImage("sales");
        await using var engine = SqlDatabaseEngine.Create("recover", new() { StorageStrategy = snapshot });

        // Act
        var opened = await engine.OpenDatabaseAsync("sales", token);
        int coldReads = reads;
        var cached = await engine.OpenDatabaseAsync("SALES", token);

        // Assert
        cached.ShouldBeSameAs(opened);
        reads.ShouldBe(coldReads);
        snapshot.OpenCount.ShouldBe(1);
        headers.ShouldBe(1);
        engine.GetStorageSnapshot().ShouldHaveSingleItem().ShouldBeSameAs(opened.DataStorage);
        if (!dirty)
        {
            writes.ShouldBe(0);
            var after = snapshot.GetDurableImage("sales");
            after.Data.ShouldBe(before.Data);
            after.Journal.ShouldBe(before.Journal);
            after.Backup.ShouldBe(before.Backup);
        }
        await AssertOneRowAsync(cached, token);
    }

    private async Task<(TransactionSequence Writer, long Heap, long Leaf, List<byte[]> Records)> CaptureCrashAsync(CancellationToken token)
    {
        var strategy = new CrashCaptureSqlStorageStrategy();
        await using var first = SqlDatabaseEngine.Create("first", new()
        {
            StorageStrategy = strategy, Durability = StorageCommitDurability.Synchronous, MaintenanceInterval = TimeSpan.FromHours(1),
            CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var database = await first.CreateDatabaseAsync("sales", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE orders (id INT PRIMARY KEY)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO orders VALUES (1), (3)", cancellationToken: token);
        await session.ExecuteAsync("DELETE FROM orders WHERE id = 3", cancellationToken: token);
        database.Coordinator.Checkpoint(token);
        await using var transaction = await session.BeginTransactionAsync(token);
        await session.ExecuteAsync("INSERT INTO orders VALUES (2)", cancellationToken: token);
        database.DataStorage.WriteAheadJournal.Flush();
        var owner = database.Catalog.Tables.ShouldHaveSingleItem().ObjectId;
        long heap = (long)database.DataStorage.GetOwnerPages(owner).ShouldHaveSingleItem();
        long leaf = database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId;
        strategy.WriteDurableImages("sales", Directory.CreateDirectory(Path.Combine(_root, "sales")).FullName);
        return (transaction.Context.Sequence, heap, leaf, Records(database));
    }

    private static List<byte[]> Records(SqlDatabase database)
    {
        var result = new List<byte[]>();
        using var scan = SqlTestCatalog.Scan(database);
        while (scan.MoveNext()) { result.Add(scan.Current.Bytes.ToArray()); }
        result.ShouldNotBeEmpty();
        return result;
    }

    private static async Task AssertRecoveredAsync(SqlDatabase database, TransactionSequence writer, long leaf,
        IReadOnlyList<byte[]> records, CancellationToken token)
    {
        database.Catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId.ShouldBe(leaf);
        database.Coordinator.RunVersionPurgePass(token);
        var after = Records(database);
        after.Count.ShouldBe(records.Count);
        for (int index = 0; index < after.Count; ++index) { after[index].ShouldBe(records[index]); }
        await AssertOneRowAsync(database, token);
        using (var rows = database.DataStorage.GetUnitIterator(database.Catalog.Tables.ShouldHaveSingleItem().ObjectId))
        {
            rows.MoveNext().ShouldBeTrue();
            RecordVersionStamp.ReadStamps(rows.Current.Data.Span).Writer.ShouldNotBe(writer);
            rows.MoveNext().ShouldBeFalse();
        }
        using var check = database.DataStorage.BeginTransaction();
        (await database.IndexManager.PurgeWritersAsync(check, new HashSet<TransactionSequence> { writer }, token)).ShouldBe(0L);
    }

    private static async Task AssertOneRowAsync(SqlDatabase database, CancellationToken token)
    {
        await using var reader = await database.CreateSessionAsync(token);
        await using var rows = (await reader.ExecuteAsync("SELECT id FROM orders", cancellationToken: token))
            .ShouldBeAssignableTo<DatabaseResultSet>();
        int count = 0;
        await foreach (var row in rows!.GetRowsAsync(token))
        {
            row.GetValue(0).ShouldBe(1);
            ++count;
        }
        count.ShouldBe(1);
    }

    // The pin hook belongs to Storage, outside SQL's test assembly grant.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "PagePinnedForWrite")]
    private static extern ref Action<PageId>? PagePinnedForWrite(Database.Storage.Storage storage);
}
