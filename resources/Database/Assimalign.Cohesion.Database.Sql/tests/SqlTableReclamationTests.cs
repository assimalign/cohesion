using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Tests;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlTableReclamationTests
{
    private readonly ITestOutputHelper _output;

    public SqlTableReclamationTests(ITestOutputHelper output) { _output = output; }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - WaitDoneAsync: Should wait for the retired owner and the last purge visit")]
    public async Task WaitDoneAsync_RetirementHiddenDuringPublication_ShouldWaitForPagesAndPurgeVisit()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var retired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var engine = SqlDatabaseEngine.Create("retirement", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        var purge = engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await session.ExecuteAsync("CREATE TABLE t (id INT)", cancellationToken: timeout.Token);
        await session.ExecuteAsync("INSERT INTO t VALUES (1)", cancellationToken: timeout.Token);
        ulong owner = TableId(database, "t");
        Task? duringPublication = null;
        SqlPlanExecutor.TruncatePublished = () =>
        {
            // The replacement is committed but the visibility marker still hides the old intent.
            database.TableReclamation.RunBatch(timeout.Token);
            purge.WaitForLanes(TimeSpan.FromSeconds(30)).ShouldBeTrue();
            database.TableReclamation.HasWork.ShouldBeFalse();
            database.Catalog.CaptureTableReclamations().ShouldBeEmpty();
            database.DataStorage.GetOwnerPages(owner).ShouldHaveSingleItem();
            duringPublication = WaitDoneAsync(database, [owner], timeout.Token);
            duringPublication.IsCompleted.ShouldBeFalse("The retired owner still holds a page");
        };
        purge.AfterDatabase = (current, _) =>
        {
            if (current.TableReclamation.ReclaimedPages == 0) { return; }
            retired.Set();
            release.Wait(timeout.Token);
        };
        try
        {
            // Act
            await session.ExecuteAsync("TRUNCATE t", cancellationToken: timeout.Token);
            retired.Wait(timeout.Token);
            var duringVisit = WaitDoneAsync(database, [owner], timeout.Token);

            // Assert
            database.DataStorage.GetOwnerPages(owner).ShouldBeEmpty();
            database.CatalogStorage.GetOwnerPages(owner).ShouldBeEmpty();
            duringVisit.IsCompleted.ShouldBeFalse("The purge lane is still finishing the visit");
            release.Set();
            await duringPublication.ShouldNotBeNull();
            await duringVisit;
        }
        finally
        {
            SqlPlanExecutor.TruncatePublished = null;
            purge.AfterDatabase = null;
            release.Set();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - RunBatch: Should complete a checkpoint deferred after admission before reclaiming the owner")]
    public async Task RunBatch_CheckpointDueAfterAdmission_ShouldCheckpointBeforeReclaimingOwner()
    {
        // Arrange
        var guard = TimeSpan.FromSeconds(30);
        using var timeout = new CancellationTokenSource(guard);
        using var admitted = new ManualResetEventSlim();
        using var allowYield = new ManualResetEventSlim();
        using var deferred = new ManualResetEventSlim();
        using var retryOrCommit = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        await using var engine = SqlDatabaseEngine.Create("reclamation-yield", new()
        {
            CheckpointJournalSize = 0, CheckpointInterval = TimeSpan.FromHours(1),
            MaintenanceInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
        });
        var control = await engine.CreateDatabaseAsync("control");
        var held = await engine.CreateDatabaseAsync("held");
        var reclamation = held.TableReclamation;
        var checkpoint = engine.Workers.OfType<SqlCheckpointWorker>().Single();
        var purge = engine.Workers.OfType<SqlVersionPurgeWorker>().Single();

        static async Task<ulong> DropPopulatedTableAsync(SqlDatabase database)
        {
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE retired (id INT)");
            await session.ExecuteAsync("INSERT INTO retired VALUES (1)");
            ulong owner = TableId(database, "retired");
            database.DataStorage.GetOwnerPages(owner).ShouldHaveSingleItem();
            (await session.ExecuteAsync("DROP TABLE retired")).Status.ShouldBe(DatabaseResultStatus.Success);
            return owner;
        }

        ulong controlOwner = await DropPopulatedTableAsync(control);
        await WaitDoneAsync(control, [controlOwner], timeout.Token);
        control.TableReclamation.ReclaimedPages.ShouldBe(1);
        Thread? admittedThread = null, checkpointThread = null;
        reclamation.AfterAdmission = (_, token) =>
        {
            admittedThread = Thread.CurrentThread;
            admitted.Set();
            allowYield.Wait(token);
        };
        // Observe the first visit after it releases the run lock, before the next visit starts.
        var pendingAfterYield = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        purge.AfterDatabase = (database, _) =>
        {
            if (database == held && admitted.IsSet) { pendingAfterYield.TrySetResult(reclamation.HasWork); }
        };
        checkpoint.PassCompleted = pass =>
        {
            if (pass.Visits.Any(visit => visit.Database == held.Name.ToString()
                && visit.Reason == DatabaseWorkerPass.VisitReason.Deferred)) { deferred.Set(); }
        };
        try
        {
            // Act: make the already-written journal size-due only after the first check and admission.
            ulong owner = await DropPopulatedTableAsync(held);
            admitted.Wait(guard).ShouldBeTrue("Waiting for reclamation to acquire data admission");
            held.DataStorage.CheckpointJournalSize = 1;
            held.DataStorage.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeTrue();
            engine.CheckpointNeededSignal.Set();
            deferred.Wait(guard).ShouldBeTrue("Waiting for the checkpoint lane to defer to the admitted pass");
            CheckpointLoad.SetBeforeCheckpoint(held.Coordinator, _ =>
                Interlocked.CompareExchange(ref checkpointThread, Thread.CurrentThread, null));

            // Park the retry before it can free anything. A commit by the first pass wakes the
            // same observer so a missing yield fails on the page count without waiting for a retry.
            reclamation.BeforeBatch = (_, token) => { retryOrCommit.Set(); resume.Wait(token); };
            reclamation.AfterBatch = (_, _) => retryOrCommit.Set();
            allowYield.Set();
            (await pendingAfterYield.Task.WaitAsync(timeout.Token)).ShouldBeTrue("The yielded owner still needs reclamation");
            retryOrCommit.Wait(guard).ShouldBeTrue("Waiting for reclamation to retry or commit its first batch");

            // Assert: lease disposal finished the pending checkpoint before any owner pages were freed.
            reclamation.ReclaimedPages.ShouldBe(0);
            checkpointThread.ShouldBeSameAs(admittedThread);
            held.DataStorage.JournalBytesSinceCheckpoint.ShouldBe(0);
            held.DataStorage.GetOwnerPages(owner).ShouldHaveSingleItem();
            held.Catalog.GetPendingTableReclamations().ShouldBe([owner]);

            resume.Set();
            await WaitDoneAsync(held, [owner], timeout.Token);
            reclamation.ReclaimedPages.ShouldBe(control.TableReclamation.ReclaimedPages);
            held.DataStorage.GetOwnerPages(owner).ShouldBeEmpty();
            held.CatalogStorage.GetOwnerPages(owner).ShouldBeEmpty();
            held.DataStorage.FreeSpaceMap.FreePageCount.ShouldBe(control.DataStorage.FreeSpaceMap.FreePageCount);
            held.CatalogStorage.FreeSpaceMap.FreePageCount.ShouldBe(control.CatalogStorage.FreeSpaceMap.FreePageCount);
        }
        finally
        {
            allowYield.Set();
            resume.Set();
            reclamation.AfterAdmission = null;
            reclamation.BeforeBatch = null;
            reclamation.AfterBatch = null;
            purge.AfterDatabase = null;
            checkpoint.PassCompleted = null;
            CheckpointLoad.SetBeforeCheckpoint(held.Coordinator, null);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Concurrent large catalog CREATE/DROP never fails maintenance and reclaims every retired identity")]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1500)]
    public async Task DropTable_ConcurrentLargeDefinitions_ShouldReclaimWithoutMaintenanceFailures(bool fileBacked, int lanePauseMilliseconds)
    {
        // Arrange: each definition occupies a catalog page which DROP can clear and reuse.
        string path = Path.Combine(Environment.CurrentDirectory, "_out", "1443", Guid.NewGuid().ToString("N"));
        // A hang guard only. The work floor below (1,000 durable cycles per lane) does not shrink on a slow
        // runner: the file-backed case on macOS ran past a 90 s guard once on CI, at a commit whose other
        // macOS run passed.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try
        {
            var options = new SqlDatabaseEngineOptions { MaintenanceInterval = TimeSpan.FromMilliseconds(2) };
            if (fileBacked) { options.RootPath = path; }
            await using var engine = SqlDatabaseEngine.Create("catalog-discovery-race", options);
            var database = await engine.CreateDatabaseAsync("db", timeout.Token);
            var worker = engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
            var observed = new ConcurrentQueue<DatabaseWorkerPass>();
            worker.PassCompleted = observed.Enqueue;
            int pumpBackoffs = 0;
            using var pump = WorkerPumpObservation.Create(worker,
                _ => Interlocked.Increment(ref pumpBackoffs), _ => { });
            var retired = new ConcurrentBag<ulong>();
            int passes = 0;
            int batches = 0;
            worker.BeforeFullPass = _ =>
            {
                if (Interlocked.Increment(ref passes) == 1) { Thread.Sleep(lanePauseMilliseconds); }
            };
            database.TableReclamation.AfterBatch = (_, _) => Interlocked.Increment(ref batches);
            string payload = new('x', 6000);
            var elapsed = Stopwatch.StartNew();

            // Act: only public session operations drive DDL, alongside the normal engine worker.
            var cycles = await Task.WhenAll(Enumerable.Range(0, 3).Select(index => DedicatedTestTask.Run(async () =>
            {
                await using var session = await database.CreateSessionAsync(timeout.Token);
                int completed = 0;
                do
                {
                    await session.ExecuteAsync($"CREATE TABLE t{index} (id INT, payload VARCHAR(7000) DEFAULT '{payload}')", cancellationToken: timeout.Token);
                    retired.Add(TableId(database, $"t{index}"));
                    await session.ExecuteAsync($"INSERT INTO t{index} (id) VALUES (1)", cancellationToken: timeout.Token);
                    await session.ExecuteAsync($"DROP TABLE t{index}", cancellationToken: timeout.Token);
                    completed++;
                } while (elapsed.Elapsed < TimeSpan.FromSeconds(15) || completed < 1000
                    || Volatile.Read(ref passes) < 50 || Volatile.Read(ref batches) < 50);
                return completed;
            }, timeout.Token)));
            await WaitDoneAsync(database, retired, timeout.Token);

            // Assert: retain every operational failure, even if a later retry succeeds. A slow
            // lane may report an advisory; it must settle after the observed work completes.
            cycles.ShouldAllBe(count => count >= 1000);
            passes.ShouldBeGreaterThanOrEqualTo(50);
            batches.ShouldBeGreaterThanOrEqualTo(50);
            foreach (ulong id in retired)
            {
                database.DataStorage.GetOwnerPages(id).ShouldBeEmpty();
                database.CatalogStorage.GetOwnerPages(id).ShouldBeEmpty();
            }
            database.Catalog.Tables.ShouldBeEmpty();
            database.TableReclamation.ReclaimedPages.ShouldBe(retired.Count);
            AssertSpaceMap(database.DataStorage);
            AssertSpaceMap(database.CatalogStorage);
            _output.WriteLine($"DDL cycles={retired.Count}; full passes={passes}; completed batches={batches}; failures={worker.FailureCount}");
            observed.ShouldNotBeEmpty();
            observed.Where(pass => pass.PassThrew || pass.Visits.Any(visit =>
                visit.Reason == DatabaseWorkerPass.VisitReason.Failed || visit.Offline || visit.GiveUpRequested))
                .Select(pass => $"pass {pass.Number}: {string.Join(", ", pass.Visits.Select(visit => visit.Reason))}")
                .ShouldBeEmpty();
            Volatile.Read(ref pumpBackoffs).ShouldBe(0);
            pump.Failure.ShouldBeNull();
            worker.PassObserverFailure.ShouldBeNull();
            while (worker.Fault is not null) { await Task.Delay(5, timeout.Token); }
            worker.Fault.ShouldBeNull();
        }
        finally
        {
            if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DROP unpublishes immediately, then reclaims bounded batches and reuses rows and indexes")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropTable_PopulatedTable_ShouldReclaimAndReuseAllPages(bool fileBacked)
    {
        // Arrange
        string path = Path.Combine(Environment.CurrentDirectory, "_out", "1443", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        try
        {
            var options = new SqlDatabaseEngineOptions();
            if (fileBacked) { options.RootPath = path; }
            await using var engine = SqlDatabaseEngine.Create("reclaim", options);
            var database = await engine.CreateDatabaseAsync("db", timeout.Token);
            await using var session = await database.CreateSessionAsync(timeout.Token);
            await SeedAsync(session, "t", 300, timeout.Token);
            await session.ExecuteAsync("CREATE TABLE other (id INT)", cancellationToken: timeout.Token);
            ulong id = TableId(database, "t");
            int rowsPages = database.DataStorage.GetOwnerPages(id).Count;
            rowsPages.ShouldBeGreaterThan(SqlTableReclamation.BatchSize);
            long pageCount = database.DataStorage.PageManager.PageCount;
            long freeBefore = database.DataStorage.FreeSpaceMap.FreePageCount;
            int batches = 0;
            database.TableReclamation.BeforeBatch = (_, token) => release.Wait(token);
            database.TableReclamation.AfterBatch = (_, count) =>
            {
                count.ShouldBeInRange(0, SqlTableReclamation.BatchSize);
                Interlocked.Increment(ref batches);
            };

            // Act: the worker is paused; the drop and another table's writes still finish.
            await session.ExecuteAsync("DROP TABLE t", cancellationToken: timeout.Token);
            database.Catalog.TryGetTable("dbo", "t", out _).ShouldBeFalse();
            database.TableReclamation.ReclaimedPages.ShouldBe(0);
            database.DataStorage.GetOwnerPages(id).Count.ShouldBe(rowsPages);
            database.CatalogStorage.GetOwnerPages(id).Count.ShouldBe(1);
            await session.ExecuteAsync("INSERT INTO other VALUES (7)", cancellationToken: timeout.Token);
            await session.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, payload VARCHAR(2000))", cancellationToken: timeout.Token);
            TableId(database, "t").ShouldNotBe(id);
            release.Set();
            await WaitDoneAsync(database, [id], timeout.Token);

            // Assert: index pages as well as rows return to the FSM, with the replacement intact.
            database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(rowsPages);
            database.DataStorage.GetOwnerPages(id).ShouldBeEmpty();
            database.CatalogStorage.GetOwnerPages(id).ShouldBeEmpty();
            database.DataStorage.FreeSpaceMap.FreePageCount.ShouldBeGreaterThan(freeBefore);
            batches.ShouldBeGreaterThan(1);
            await FillAsync(session, "t", 300, timeout.Token);
            database.DataStorage.PageManager.PageCount.ShouldBeLessThanOrEqualTo(pageCount + 2);
            (await CountAsync(session, "t", timeout.Token)).ShouldBe(300);
            (await CountAsync(session, "other", timeout.Token)).ShouldBe(1);
            database.Provisioning.ShouldBeNull();
        }
        finally
        {
            release.Set();
            if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Every DROP crash image through interrupted batches and retirement converges")]
    [InlineData(StorageCommitDurability.Synchronous, false)]
    [InlineData(StorageCommitDurability.Synchronous, true)]
    [InlineData(StorageCommitDurability.Grouped, false)]
    [InlineData(StorageCommitDurability.Grouped, true)]
    [InlineData(StorageCommitDurability.None, false)]
    [InlineData(StorageCommitDurability.None, true)]
    public async Task Reopen_InterruptedReclamationAndRetirement_ShouldConvergeAtEveryWrite(StorageCommitDurability durability, bool wire)
    {
        // Arrange: durable modes model power loss; None models a process crash (OS writes survive).
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var strategy = new CrashCaptureSqlStorageStrategy(durability);
        CrashCaptureSqlStorageStrategy.CrashPointRecorder recorder;
        var retirementPoints = new ConcurrentBag<int>();
        var retirementWriteStarts = new ConcurrentBag<int>();
        ulong oldId;
        ulong[] oldIndexOwners;
        ulong[] retiredOwners;
        ulong executingOwner = 0;
        ulong replacementId;
        int oldPages;
        long pages;
        int interruptedPoint = -1;
        int finalPoint = -1;
        int interrupted = 0;
        int finalBatches = 0;
        int batches = 0;
        var builder = Builder(strategy);
        builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
        builder.Options.CheckpointJournalSize = 0;
        await using (var engine = await builder.BuildAsync(timeout.Token))
        {
            var database = await engine.CreateDatabaseAsync("db", timeout.Token);
            await using var session = await database.CreateSessionAsync(timeout.Token);
            await SeedAsync(session, "t", 140, timeout.Token);
            oldId = TableId(database, "t");
            oldIndexOwners = database.IndexManager.ExportRegistrations().Where(item => item.ObjectId == oldId)
                .Select(database.IndexManager.PageOwner).ToArray();
            retiredOwners = [oldId, .. oldIndexOwners];
            oldPages = database.DataStorage.GetOwnerPages(oldId).Count;
            oldPages.ShouldBeGreaterThan(SqlTableReclamation.BatchSize);
            pages = database.DataStorage.PageManager.PageCount;
            database.TableReclamation.BeforeBatch = (owner, token) =>
            { Volatile.Write(ref executingOwner, owner); entered.Set(); release.Wait(token); };
            if (wire) { await ExecuteWireAsync(engine, "DROP TABLE t", timeout.Token); }
            else { await session.ExecuteAsync("DROP TABLE t", cancellationToken: timeout.Token); }
            entered.Wait(timeout.Token);
            await SeedAsync(session, "t", 1, timeout.Token);
            replacementId = TableId(database, "t");
            replacementId.ShouldBeGreaterThan(oldId);
            database.DataStorage.Checkpoint();
            database.CatalogStorage.Checkpoint();

            // Act: retain every durable change through rollback, all data commits, and retirement.
            using (recorder = strategy.RecordCrashPoints())
            {
                database.TableReclamation.BeforeBatchCommit = (owner, _) =>
                {
                    if (owner != oldId) { return; }
                    if (Interlocked.Exchange(ref interrupted, 1) != 0) { return; }
                    database.DataStorage.GetOwnerPages(oldId).Count.ShouldBe(oldPages);
                    // Force steal of uncommitted frees, with their WAL pre-images, then interrupt
                    // the actual bracket before Commit. Its disposal must restore every page.
                    database.DataStorage.WriteBackDirtyPages(int.MaxValue).ShouldBeGreaterThan(0);
                    interruptedPoint = recorder.Count - 1;
                    throw new OperationCanceledException("Injected active reclamation batch interruption.");
                };
                database.TableReclamation.AfterBatch = (owner, count) =>
                {
                    if (owner != oldId) { return; }
                    Interlocked.Increment(ref batches);
                    if (count < SqlTableReclamation.BatchSize)
                    {
                        database.DataStorage.GetOwnerPages(oldId).ShouldBeEmpty();
                        database.CatalogStorage.GetOwnerPages(oldId).Count.ShouldBe(1);
                        finalPoint = recorder.Count - 1;
                        Interlocked.Increment(ref finalBatches);
                    }
                };
                strategy.DurableStorageChanged = catalog =>
                {
                    if (catalog && Volatile.Read(ref finalBatches) > 0 && Volatile.Read(ref executingOwner) == oldId)
                    {
                        // These callbacks run inside retirement I/O, before its Commit returns.
                        retirementPoints.Add(recorder.Count - 1);
                    }
                };
                strategy.StorageWriteStarting = catalog =>
                {
                    if (catalog && Volatile.Read(ref finalBatches) > 0 && Volatile.Read(ref executingOwner) == oldId)
                    {
                        retirementWriteStarts.Add(recorder.Count - 1);
                    }
                };
                release.Set();
                await WaitDoneAsync(database, retiredOwners, timeout.Token);
                strategy.DurableStorageChanged = null;
                strategy.StorageWriteStarting = null;
            }

            // Assert the corpus covers the required boundaries, not merely pauses between batches.
            interrupted.ShouldBe(1);
            interruptedPoint.ShouldBeGreaterThan(0);
            finalBatches.ShouldBe(1);
            batches.ShouldBeGreaterThanOrEqualTo(2);
            finalPoint.ShouldBeGreaterThan(interruptedPoint);
            retirementPoints.ShouldNotBeEmpty();
            retirementWriteStarts.ShouldNotBeEmpty();
            retirementWriteStarts.ShouldAllBe(point => point > finalPoint);
            retirementPoints.ShouldAllBe(point => point > finalPoint);
            recorder.Count.ShouldBeGreaterThan(retirementPoints.Max());
            engine.Workers.Single(worker => worker.Kind == DatabaseEngineWorkerKind.VersionPurge).FailureCount.ShouldBe(1);
            _output.WriteLine($"{durability}, wire={wire}: {recorder.Count} crash images; interrupted={interruptedPoint}; final data commit={finalPoint}; retirement=[{string.Join(", ", retirementPoints.Order())}]");
        }

        for (int point = 0; point < recorder.Count; point++)
        {
            // Assert: freeze resumed reclamation so each recovered intermediate state is checked.
            using var resume = new ManualResetEventSlim();
            var recovering = Builder(recorder.Open(point));
            recovering.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
            recovering.Options.CheckpointJournalSize = 0;
            recovering.AddWorker(engine =>
            {
                engine.BeforeProvisioning = database => database.TableReclamation.BeforeBatch = (_, token) => resume.Wait(token);
                return new RecordingWorker(engine);
            });
            await using var reopened = await recovering.BuildAsync(timeout.Token);
            var recovered = await reopened.OpenDatabaseAsync("db", timeout.Token);
            await using var replacement = await recovered.CreateSessionAsync(timeout.Token);
            TableId(recovered, "t").ShouldBe(replacementId);
            (await CountAsync(replacement, "t", timeout.Token)).ShouldBe(1);
            if (point == interruptedPoint)
            {
                recovered.DataStorage.GetOwnerPages(oldId).Count.ShouldBe(oldPages);
            }
            if (point == finalPoint)
            {
                recovered.DataStorage.GetOwnerPages(oldId).ShouldBeEmpty();
                recovered.CatalogStorage.GetOwnerPages(oldId).Count.ShouldBe(1);
            }
            if (retirementWriteStarts.Contains(point))
            {
                // Retirement has begun but its journal write has not reached the backing store.
                recovered.CatalogStorage.GetOwnerPages(oldId).Count.ShouldBe(1);
            }
            AssertSpaceMap(recovered.DataStorage);
            AssertSpaceMap(recovered.CatalogStorage);
            resume.Set();
            await WaitDoneAsync(recovered, retiredOwners, timeout.Token);
            recovered.DataStorage.GetOwnerPages(oldId).ShouldBeEmpty();
            recovered.CatalogStorage.GetOwnerPages(oldId).ShouldBeEmpty();
            foreach (ulong owner in oldIndexOwners)
            {
                recovered.DataStorage.GetOwnerIndexPages(owner).ShouldBeEmpty();
                recovered.CatalogStorage.GetOwnerPages(owner).ShouldBeEmpty();
            }
            AssertSpaceMap(recovered.DataStorage, oldId);
            AssertSpaceMap(recovered.CatalogStorage, oldId);
            long free = recovered.DataStorage.FreeSpaceMap.FreePageCount;
            free.ShouldBe(recovered.DataStorage.PageManager.PageCount - 4); // headers, replacement row and PK root
            recovered.TableReclamation.Request();
            recovered.TableReclamation.RunBatch(timeout.Token);
            recovered.DataStorage.FreeSpaceMap.FreePageCount.ShouldBe(free);
            await replacement.ExecuteAsync("DELETE FROM t", cancellationToken: timeout.Token);
            await FillAsync(replacement, "t", 140, timeout.Token);
            recovered.DataStorage.PageManager.PageCount.ShouldBeLessThanOrEqualTo(pages + 2);
            (await CountAsync(replacement, "t", timeout.Token)).ShouldBe(140);
            var seek = (await replacement.ExecuteAsync("SELECT payload FROM t WHERE id = 139", cancellationToken: timeout.Token)).ShouldBeAssignableTo<DatabaseResultSet>();
            int found = 0;
            await foreach (var row in seek.GetRowsAsync(timeout.Token)) { row.GetValue(0).ShouldBe(new string('x', 1800)); found++; }
            found.ShouldBe(1);
            AssertSpaceMap(recovered.DataStorage, oldId);
            reopened.Workers.ShouldAllBe(worker => worker.FailureCount == 0);
            if (wire) { await ExecuteWireAsync(reopened, "SELECT * FROM t", timeout.Token); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - DROP coexists with deferred provisioning and waits for the same table")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropTable_PendingProvisioning_ShouldRespectTableReservation(bool sameTable)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        await using var engine = SqlDatabaseEngine.Create("provision-and-reclaim", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        SqlSchema Definition(bool index) => SqlSchema.Create("db", schema => schema.Table<Item>("items", table =>
        {
            table.Column(row => row.Id);
            table.Column(row => row.Payload);
            if (index) { table.Index(row => row.Id); }
        }));
        await database.ApplySchemaAsync(Definition(false).Compile(), timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await FillAsync(session, "items", 100, timeout.Token);
        await SeedAsync(session, "retired", 100, timeout.Token);
        await session.ExecuteAsync("CREATE TABLE other (id INT)", cancellationToken: timeout.Token);
        ulong owner = TableId(database, sameTable ? "items" : "retired");
        database.SchemaProvisioner.BeforeDeferredStep = (_, token) => { entered.Set(); release.Wait(token); };
        await database.SchemaProvisioner.ApplyAsync(Definition(true).Compile(), timeout.Token, deferDataScalingSteps: true);
        entered.Wait(timeout.Token);
        await using var dropper = sameTable ? database.CreateSchemaSession("db", timeout.Token) : await database.CreateSessionAsync(timeout.Token);

        // Act: the reserved table waits in the lock manager; an unrelated drop unpublishes immediately.
        Task<DatabaseResult> dropping = dropper.ExecuteAsync(sameTable ? "DROP TABLE items" : "DROP TABLE retired", cancellationToken: timeout.Token).AsTask();
        int writes = 0;
        var elapsed = Stopwatch.StartNew();
        try
        {
            if (!sameTable) { await dropping; }
            do
            {
                await session.ExecuteAsync("INSERT INTO other VALUES (1)", cancellationToken: timeout.Token);
                if (sameTable) { dropping.IsCompleted.ShouldBeFalse(); }
                database.TableReclamation.RunBatch(timeout.Token);
                writes++;
                timeout.Token.ThrowIfCancellationRequested();
            } while (elapsed.Elapsed < TimeSpan.FromMilliseconds(100) || writes < 10);
            database.TableReclamation.ReclaimedPages.ShouldBe(0);
        }
        finally { release.Set(); }
        await dropping;
        await WaitDoneAsync(database, [owner], timeout.Token);

        // Assert
        writes.ShouldBeGreaterThanOrEqualTo(10);
        database.Catalog.TryGetTable("dbo", sameTable ? "items" : "retired", out _).ShouldBeFalse();
        database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(0);
        (await CountAsync(session, "other", timeout.Token)).ShouldBe(writes);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Build drops typed and scripted tables without reclaiming any pages")]
    [InlineData(false, 0)]
    [InlineData(false, 300)]
    [InlineData(true, 0)]
    [InlineData(true, 300)]
    public async Task BuildAsync_DeclaredDrop_ShouldDoNoPageReclamation(bool scripted, int rows)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var strategy = new CrashCaptureSqlStorageStrategy();
        var original = SqlSchema.Create("db", schema => schema.Table<Item>("t", table =>
        {
            table.Column(row => row.Id);
            table.Column(row => row.Payload);
        }));
        ulong retired;
        int ownedPages;
        long freePages;
        await using (var engine = await Builder(strategy).BuildAsync(timeout.Token))
        {
            var database = await engine.CreateDatabaseAsync("db", timeout.Token);
            if (scripted)
            {
                await using var schemaSession = database.CreateSchemaSession("db", timeout.Token);
                await schemaSession.ExecuteAsync("CREATE TABLE t (Id INT, Payload VARCHAR(2000))", cancellationToken: timeout.Token);
            }
            else { await database.ApplySchemaAsync(original.Compile(), timeout.Token); }
            await using var session = await database.CreateSessionAsync(timeout.Token);
            await FillAsync(session, "t", rows, timeout.Token);
            retired = TableId(database, "t");
            ownedPages = database.DataStorage.GetOwnerPages(retired).Count;
            freePages = database.DataStorage.FreeSpaceMap.FreePageCount;
            strategy = strategy.CaptureDurableImages();
        }
        using var pause = new ManualResetEventSlim();
        var builder = Builder(strategy);
        int insideBuild = 0;
        builder.AddWorker(engine =>
        {
            engine.BeforeProvisioning = database =>
            {
                database.TableReclamation.BeforeBatch = (_, token) => pause.Wait(token);
                database.SchemaProvisioner.BeforeJointPublication = _ =>
                {
                    database.TableReclamation.RunBatch(timeout.Token);
                    database.TableReclamation.ReclaimedPages.ShouldBe(0);
                    Interlocked.Increment(ref insideBuild);
                };
            };
            return new RecordingWorker(engine);
        });
        builder.AddDatabase("db", database =>
        {
            if (scripted) { database.Script("drop", "DROP TABLE t"); }
            else { database.Schema(SqlSchema.Create("db", schema => schema.AllowDestructiveChanges())); }
        });

        // Act
        await using var built = await builder.BuildAsync(timeout.Token);
        var result = await built.OpenDatabaseAsync("db", timeout.Token);

        // Assert
        result.Catalog.TryGetTable("dbo", "t", out _).ShouldBeFalse();
        result.TableReclamation.ReclaimedPages.ShouldBe(0);
        result.DataStorage.GetOwnerPages(retired).Count.ShouldBe(ownedPages);
        result.DataStorage.FreeSpaceMap.FreePageCount.ShouldBe(freePages);
        if (!scripted) { insideBuild.ShouldBeGreaterThan(0); }
        pause.Set();
        await WaitDoneAsync(result, [retired], timeout.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A pre-drop snapshot pins reclamation without blocking other tables")]
    public async Task DropTable_OldSnapshot_ShouldWaitForItsHorizon()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("horizon", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(session, "t", 100, timeout.Token);
        await session.ExecuteAsync("CREATE TABLE other (id INT)", cancellationToken: timeout.Token);
        await using var old = await database.CreateSessionAsync(timeout.Token);
        ulong owner = TableId(database, "t");
        var transaction = await old.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);

        // Act: exercise the worker repeatedly while the old snapshot is alive.
        await session.ExecuteAsync("DROP TABLE t", cancellationToken: timeout.Token);
        int passes = 0;
        var elapsed = Stopwatch.StartNew();
        do
        {
            database.TableReclamation.RunBatch(timeout.Token);
            await session.ExecuteAsync("INSERT INTO other VALUES (1)", cancellationToken: timeout.Token);
            passes++;
            timeout.Token.ThrowIfCancellationRequested();
        } while (elapsed.Elapsed < TimeSpan.FromMilliseconds(100) || passes < 10);

        // Assert
        passes.ShouldBeGreaterThanOrEqualTo(10);
        database.TableReclamation.ReclaimedPages.ShouldBe(0);
        await transaction.CommitAsync(timeout.Token);
        await WaitDoneAsync(database, [owner], timeout.Token);
        database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - A mid-scan reader never observes freed or reused pages after DROP")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DropTable_ReaderMidScan_ShouldRetainItsPagesUntilStatementEnds(bool rollbackReader, bool indexed)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int visits = 0;
        var builder = SqlDatabaseEngine.CreateBuilder("scan-reclamation");
        builder.Functions.Add(SqlScalarFunction.Create("hold_row", (long id) =>
        {
            if (Interlocked.Increment(ref visits) == 1)
            {
                entered.Set();
                release.Wait(timeout.Token);
            }
            return id;
        }));
        await using var engine = await builder.BuildAsync(timeout.Token);
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var writer = await database.CreateSessionAsync(timeout.Token);
        // Preserve the cursor-specific half of this race under probe costing: 100 matches
        // out of 500 rows retain the seek; the scan variant still has exactly 100 rows.
        await SeedAsync(writer, "t", indexed ? 500 : 100, timeout.Token);
        await using var reader = await database.CreateSessionAsync(timeout.Token);
        ulong owner = TableId(database, "t");
        var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, timeout.Token);
        string sql = indexed ? "SELECT id FROM t WHERE id >= 0 AND id < 100 AND hold_row(id) >= 0" : "SELECT id FROM t WHERE hold_row(id) >= 0";
        var scan = DedicatedTestTask.Run(async () => await reader.ExecuteAsync(sql, cancellationToken: timeout.Token));
        try
        {
            entered.Wait(timeout.Token);

            // Act: even a rollback ending the transaction must not end the statement's lease.
            await writer.ExecuteAsync("DROP TABLE t", cancellationToken: timeout.Token);
            if (rollbackReader) { await snapshot.RollbackAsync(timeout.Token); }
            await SeedAsync(writer, "t", 100, timeout.Token);
            int passes = 0;
            var elapsed = Stopwatch.StartNew();
            do
            {
                database.TableReclamation.RunBatch(timeout.Token);
                passes++;
                timeout.Token.ThrowIfCancellationRequested();
            } while (elapsed.Elapsed < TimeSpan.FromMilliseconds(100) || passes < 10);

            // Assert
            passes.ShouldBeGreaterThanOrEqualTo(10);
            database.TableReclamation.ReclaimedPages.ShouldBe(0);
        }
        finally { release.Set(); }
        var result = (await scan).ShouldBeAssignableTo<DatabaseResultSet>();
        int read = 0;
        await foreach (var row in result.GetRowsAsync(timeout.Token)) { row.GetValue(0).ShouldNotBeNull(); read++; }
        read.ShouldBe(100);
        visits.ShouldBe(100);
        if (indexed) { reader.LastStatementMetrics.ShouldNotBeNull().AccessPath.ShouldStartWith("seek:"); }
        if (!rollbackReader) { await snapshot.CommitAsync(timeout.Token); }
        await WaitDoneAsync(database, [owner], timeout.Token);
        database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Several dropped identities reclaim independently of replacement names")]
    public async Task DropTable_SeveralTables_ShouldReclaimEveryIdentity()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("many-drops", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        foreach (string name in new[] { "a", "b", "c" }) { await SeedAsync(session, name, 20, timeout.Token); }
        var ids = database.Catalog.Tables.Select(table => table.ObjectId).ToArray();

        // Act
        foreach (string name in new[] { "a", "b", "c" }) { await session.ExecuteAsync($"DROP TABLE {name}", cancellationToken: timeout.Token); }
        await WaitDoneAsync(database, ids, timeout.Token);

        // Assert
        foreach (ulong id in ids) { database.DataStorage.GetOwnerPages(id).ShouldBeEmpty(); }
        database.Catalog.Tables.ShouldBeEmpty();
        database.TableReclamation.ReclaimedPages.ShouldBeGreaterThan(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Reclamation batches race other tables' reads and writes without taking their apply gate")]
    public async Task DropTable_ConcurrentOtherTable_ShouldReclaimWhileWritesProgress()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = SqlDatabaseEngine.Create("concurrent-reclamation", new());
        var database = await engine.CreateDatabaseAsync("db", timeout.Token);
        await using var session = await database.CreateSessionAsync(timeout.Token);
        await SeedAsync(session, "t", 3000, timeout.Token);
        ulong owner = TableId(database, "t");
        await session.ExecuteAsync("CREATE TABLE other (id INT PRIMARY KEY)", cancellationToken: timeout.Token);
        int batches = 0;
        database.TableReclamation.AfterBatch = (_, count) => { if (count > 0) { Interlocked.Increment(ref batches); } };

        // Act: run until both sides demonstrably progress, with a deadline rather than a fixed race window.
        await session.ExecuteAsync("DROP TABLE t", cancellationToken: timeout.Token);
        int writes = 0;
        var elapsed = Stopwatch.StartNew();
        do
        {
            await session.ExecuteAsync($"INSERT INTO other VALUES ({writes++})", cancellationToken: timeout.Token);
            (await CountAsync(session, "other", timeout.Token)).ShouldBe(writes);
            timeout.Token.ThrowIfCancellationRequested();
        } while (elapsed.Elapsed < TimeSpan.FromMilliseconds(150) || writes < 10 || Volatile.Read(ref batches) < 3);
        await WaitDoneAsync(database, [owner], timeout.Token);

        // Assert
        writes.ShouldBeGreaterThanOrEqualTo(10);
        batches.ShouldBeGreaterThanOrEqualTo(3);
        database.DataStorage.GetOwnerPages(owner).ShouldBeEmpty();
        (await CountAsync(session, "other", timeout.Token)).ShouldBe(writes);
    }

    private static SqlDatabaseEngineBuilder Builder(CrashCaptureSqlStorageStrategy strategy)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("reclamation");
        builder.Options.StorageStrategy = strategy;
        builder.Options.Durability = strategy.Durability;
        return builder;
    }

    private static async Task ExecuteWireAsync(SqlDatabaseEngine engine, string sql, CancellationToken cancellationToken)
    {
        await using var listener = new InMemoryConnectionListener();
        await using var server = SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions { Listener = listener });
        await server.StartAsync(cancellationToken);
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings { Database = "db", Principal = "reclamation-test", EndPoint = listener.EndPoint },
            ConnectionFactory = listener.CreateFactory(),
        });
        await using var connection = await client.ConnectAsync(cancellationToken);
        await connection.ExecuteAsync(sql, cancellationToken: cancellationToken);
    }

    private static ulong TableId(SqlDatabase database, string name)
    {
        database.Catalog.TryGetTable("dbo", name, out var table).ShouldBeTrue();
        return table.ObjectId;
    }

    private static async Task SeedAsync(SqlDatabaseSession session, string name, int rows, CancellationToken cancellationToken)
    {
        await session.ExecuteAsync($"CREATE TABLE {name} (id INT PRIMARY KEY, payload VARCHAR(2000))", cancellationToken: cancellationToken);
        await FillAsync(session, name, rows, cancellationToken);
    }

    private static async Task FillAsync(SqlDatabaseSession session, string name, int rows, CancellationToken cancellationToken)
    {
        string payload = new('x', 1800);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        for (int row = 0; row < rows; row++)
        {
            await session.ExecuteAsync($"INSERT INTO {name} VALUES ({row}, '{payload}')", cancellationToken: cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<long> CountAsync(SqlDatabaseSession session, string table, CancellationToken cancellationToken)
    {
        var result = (await session.ExecuteAsync($"SELECT COUNT(*) FROM {table}", cancellationToken: cancellationToken)).ShouldBeAssignableTo<DatabaseResultSet>();
        await foreach (var row in result.GetRowsAsync(cancellationToken)) { return (long)row.GetValue(0)!; }
        throw new InvalidOperationException();
    }

    internal static void AssertPageAccounting(SqlDatabase database, ulong? retired = null)
    {
        AssertSpaceMap(database.DataStorage, retired);
        AssertSpaceMap(database.CatalogStorage, retired);
        database.DataStorage.GetIndexOwners(0, int.MaxValue).Select(item => item.OwnerId).ShouldBe(
            database.Catalog.GetIndexRegistrations().Select(database.IndexManager.PageOwner).Order());
    }

    private static void AssertSpaceMap(Assimalign.Cohesion.Database.Storage.Storage storage, ulong? retired = null)
    {
        // Flush committed cached images before walking the file directly: GetPage deliberately
        // refuses free pages, and using IsAllocated to skip them would make this check circular.
        storage.WriteBackDirtyPages(int.MaxValue);
        long free = 0;
        var pages = new List<(ulong Owner, PageType Type, PageId Page)>();
        // Both alternating header slots occupy page zero. Page one starts the shared data chain.
        storage.FreeSpaceMap.IsAllocated((PageId)0L).ShouldBeTrue();
        storage.FreeSpaceMap.IsAllocated((PageId)1L).ShouldBeTrue();
        byte[] bytes = new byte[Page.Size];
        long pageCount = storage.Data.Length / Page.Size;
        for (long id = 1; id < pageCount; id++)
        {
            storage.Data.ReadPage((PageId)id, bytes);
            // Storage's fixed page header: type at byte 21, UInt64 owner at byte 64.
            var type = (PageType)bytes[21];
            bool isFree = type is PageType.Free or PageType.Reclaimed;
            if (type == PageType.Free) { bytes.ShouldAllBe(value => value == 0); }
            storage.FreeSpaceMap.IsAllocated((PageId)id).ShouldBe(!isFree, $"page {id} has type {type}");
            if (isFree) { free++; }
            ulong owner = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(64));
            if (retired.HasValue) { owner.ShouldNotBe(retired.Value); }
            if (type is PageType.Data or PageType.Index) { pages.Add((owner, type, (PageId)id)); }
        }
        storage.FreeSpaceMap.FreePageCount.ShouldBe(free);
        storage.PageManager.PageCount.ShouldBe(pageCount);
        storage.Data.Length.ShouldBe(storage.FreeSpaceMap.TotalPageCount * Page.Size);

        var records = pages.Where(page => page.Type == PageType.Data).ToLookup(page => page.Owner, page => page.Page);
        var indexes = pages.Where(page => page.Type == PageType.Index).ToLookup(page => page.Owner, page => page.Page);
        storage.GetIndexOwners(0, int.MaxValue).Select(item => item.OwnerId).ShouldBe(indexes.Select(group => group.Key).Order());
        foreach (ulong owner in pages.Select(page => page.Owner).Append(0UL).Append(retired ?? 0).Distinct())
        {
            storage.GetOwnerPages(owner).ShouldBe(records[owner], $"data pages of owner {owner}");
            storage.GetOwnerIndexPages(owner).ShouldBe(indexes[owner], $"index pages of owner {owner}");
        }
    }

    private static async Task WaitDoneAsync(SqlDatabase database, IEnumerable<ulong> owners, CancellationToken cancellationToken)
    {
        var purge = database.Engine.Workers.OfType<SqlVersionPurgeWorker>().Single();
        // Discovery can look idle before it publishes a fence. Check the retired owners
        // directly, include separate catalog intents and let the last purge visit finish.
        while (database.Catalog.CaptureTableReclamations().Length != 0 ||
            owners.Any(owner => database.DataStorage.HasOwnerPages(owner) ||
                database.DataStorage.GetOwnerIndexPageCount(owner) != 0 || database.CatalogStorage.HasOwnerPages(owner)) ||
            !purge.WaitForLanes(TimeSpan.Zero))
        { await Task.Delay(5, cancellationToken); }
        database.OfflineError.ShouldBeNull();
    }

    private sealed record Item(int Id, string Payload);
}
