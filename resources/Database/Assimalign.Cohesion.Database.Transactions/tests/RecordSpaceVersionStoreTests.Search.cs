using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public partial class RecordSpaceVersionStoreTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - An open whose writers all committed leaves a damaged page to the purge")]
    public async Task AnalyzeAndScrub_EveryWriterCommitted_ShouldSkipDamagedPageAndReportItOnce()
    {
        // Arrange
        var (image, pages) = await CaptureAsync(5);
        Damage(image.Data, pages[1]);
        Damage(image.Data, pages[3]);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { SearchVisitLimit = 1 };

        // Act
        Recover(coordinator);
        var failures = new List<StorageCorruptionException>();
        long pruned = 0;
        int visits = 0;
        while (coordinator.HasVersionSearchWork)
        {
            visits++;
            try { pruned += coordinator.ContinueVersionPurge(); }
            catch (StorageCorruptionException failure) { failures.Add(failure); }
        }

        // Assert
        failures.ShouldHaveSingleItem().PageId.ShouldBe(pages[1]);
        visits.ShouldBe((int)storage.PageManager.PageCount - 1);
        pruned.ShouldBe(3);
        pages.Where(page => storage.FreeSpaceMap.IsAllocated(page)).ShouldBe([pages[1], pages[3]]);
        coordinator.RunVersionPurgePass(default).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - An open with an unfinished writer reads every page and refuses a damaged one")]
    public async Task AnalyzeAndScrub_UnfinishedWriter_ShouldReadEveryPage()
    {
        // Arrange
        var (image, pages) = await CaptureAsync(3, unfinished: true);
        byte[] damaged = [.. image.Data];
        Damage(damaged, pages[1]);
        using var refused = new UndoTestStorage(image: (damaged, image.Journal));
        await using var refusing = new TransactionCoordinator(refused, refused.Log, refused.Records);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);

        // Act
        var failure = Should.Throw<StorageCorruptionException>(() => refusing.AnalyzeAndScrub());
        Recover(coordinator);

        // Assert
        failure.PageId.ShouldBe(pages[1]);
        coordinator.HasVersionSearchWork.ShouldBeFalse();
        coordinator.VersionStore.PrunableCount.ShouldBe(3);
        coordinator.RunVersionPurgePass(default).ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - A purge somebody asks for ends the search, a worker's visit is bounded")]
    [InlineData("pass")]
    [InlineData("store")]
    [InlineData("visits")]
    public async Task RunVersionPurgePass_VersionsFromBeforeTheOpen_ShouldReclaimAll(string way)
    {
        // Arrange
        var (image, pages) = await CaptureAsync(9);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { SearchVisitLimit = 4 };
        Recover(coordinator);
        long first = coordinator.RunVersionPurgePass(default, finishSearch: false);
        var steps = new List<long>();

        // Act
        if (way == "pass") { steps.Add(coordinator.RunVersionPurgePass(default)); }
        if (way == "store") { steps.Add(await coordinator.VersionStore.PruneAsync(coordinator.PruneBound)); }
        while (coordinator.HasVersionSearchWork) { steps.Add(coordinator.ContinueVersionPurge()); }

        // Assert
        first.ShouldBeInRange(1, 4);
        (first + steps.Sum()).ShouldBe(9);
        steps.ShouldAllBe(step => step <= (way == "visits" ? 4 : 9));
        steps.Count.ShouldBe(way == "visits" ? (int)(storage.PageManager.PageCount - 2) / 4 : 1);
        pages.ShouldAllBe(page => !storage.FreeSpaceMap.IsAllocated(page));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - The search leaves the deletes of running writers alone")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContinueVersionPurge_DeleteOfRunningWriter_ShouldStayUntilItCommits(bool commit)
    {
        // Arrange
        var (image, pages) = await CaptureAsync(2, live: 1);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);
        ulong location = UndoTestStorage.Pack(pages[2], 0);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            storage.Update(bracket, location, RecordVersionStamp.WithDeleter(storage.Read(location).Span, writer.Sequence));
            coordinator.VersionStore.RecordTombstoned(writer.Sequence, pages[2], 0);
            return true;
        });

        // Act
        long during = coordinator.RunVersionPurgePass(default);
        int waiting = coordinator.VersionStore.PrunableCount;
        if (commit) { await coordinator.CommitAsync(writer); }
        else { await coordinator.RollbackAsync(writer); }
        long after = coordinator.RunVersionPurgePass(default);

        // Assert
        during.ShouldBe(2);
        waiting.ShouldBe(0);
        after.ShouldBe(commit ? 1 : 0);
        storage.FreeSpaceMap.IsAllocated(pages[2]).ShouldBe(!commit);
        if (!commit) { RecordVersionStamp.ReadStamps(storage.Read(location).Span).Deleter.ShouldBe(TransactionSequence.None); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A page that got another owner before the search reached it keeps its records")]
    public async Task ContinueVersionPurge_PageUsedAgain_ShouldKeepTheNewRecords()
    {
        // Arrange
        var (image, pages) = await CaptureAsync(4);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { SearchVisitLimit = 1 };
        Recover(coordinator);
        PageId used;
        using (var bracket = storage.BeginTransaction())
        {
            foreach (var page in pages) { storage.Delete(bracket, UndoTestStorage.Pack(page, 0)); }
            bracket.Commit();
        }
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        used = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var row = storage.Insert(bracket, Stamped(writer.Sequence, TransactionSequence.None, 5), 99);
            coordinator.VersionStore.RecordCreated(writer.Sequence, row.PageId, row.SlotIndex);
            return row.PageId;
        });
        await coordinator.CommitAsync(writer);

        // Act
        long pruned = 0;
        while (coordinator.HasVersionSearchWork) { pruned += coordinator.ContinueVersionPurge(); }

        // Assert
        pages.ShouldContain(used);
        pruned.ShouldBe(0);
        storage.TryReadRecord(used, 0, 99, out _).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - The search looks for records in data pages only")]
    public async Task RunVersionPurgePass_PageOfAnotherType_ShouldNotReadSlots()
    {
        // Arrange: the index page holds bytes that would be an old version in a data page.
        var (image, _) = await CaptureAsync(2);
        PageId index;
        using (var before = new UndoTestStorage(image: image))
        {
            await using var writing = new TransactionCoordinator(before, before.Log, before.Records);
            Recover(writing);
            using (var bracket = before.BeginTransaction())
            {
                using (var page = before.AllocatePageForWrite(bracket, PageType.Index, ownerId: 7))
                {
                    index = page.Id;
                    var slots = new SlottedPage(page.Page);
                    slots.Initialize();
                    slots.InsertSlot(Large(TransactionSequence.None, new TransactionSequence(1)));
                }
                bracket.Commit();
            }
            writing.Checkpoint();
            before.FlushDurable();
            image = before.Capture();
        }
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);

        // Act
        int found = await coordinator.VersionStore.SearchAsync(int.MaxValue, finish: true, default);
        long pruned = coordinator.RunVersionPurgePass(default);

        // Assert
        found.ShouldBe(2);
        pruned.ShouldBe(2);
        coordinator.HasVersionSearchWork.ShouldBeFalse();
        using var kept = storage.PageManager.GetPage(index);
        new SlottedPage(kept.Page).GetSlotLength(0).ShouldBe(7000);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - An undo that fails does not stop the search and does not hide its report")]
    public async Task RunVersionPurgePass_FailingUndo_ShouldSearchAndReportTheDamageLater()
    {
        // Arrange
        var (image, pages) = await CaptureAsync(9);
        Damage(image.Data, pages[4]);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        ulong row = await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var created = storage.Insert(bracket, Large(writer.Sequence, TransactionSequence.None), 8);
            coordinator.VersionStore.RecordCreated(writer.Sequence, created.PageId, created.SlotIndex);
            return UndoTestStorage.Pack(created.PageId, created.SlotIndex);
        });
        using var blocker = storage.BeginTransaction();
        storage.Update(blocker, row, storage.Read(row).Span);
        await coordinator.RollbackAsync(writer);

        // Act
        Should.Throw<StorageTransactionException>(() => coordinator.RunVersionPurgePass(default));
        var left = pages.Where(page => storage.FreeSpaceMap.IsAllocated(page)).ToList();
        blocker.Rollback();
        var failure = Should.Throw<StorageCorruptionException>(() => coordinator.RunVersionPurgePass(default));

        // Assert
        left.ShouldBe([pages[4]]);
        failure.PageId.ShouldBe(pages[4]);
        coordinator.RunVersionPurgePass(default).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A canceled purge leaves the report of a damaged page to the next one")]
    public async Task RunVersionPurgePass_CanceledAfterDamagedPage_ShouldReportItNextTime()
    {
        // Arrange
        var (image, pages) = await CaptureAsync(40);
        Damage(image.Data, pages[1]);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);
        using var stop = new CancellationTokenSource();
        int found = 0;
        storage.LocationPacked = () => { if (++found == 20) { stop.Cancel(); } };

        // Act
        Should.Throw<OperationCanceledException>(() => coordinator.RunVersionPurgePass(stop.Token));
        storage.LocationPacked = null;
        var failure = Should.Throw<StorageCorruptionException>(() => coordinator.RunVersionPurgePass(default));

        // Assert
        failure.PageId.ShouldBe(pages[1]);
        pages.Where(page => storage.FreeSpaceMap.IsAllocated(page)).ShouldBe([pages[1]]);
        coordinator.RunVersionPurgePass(default).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - A full page cache delays the search of a page, and one that stays full skips it")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task RunVersionPurgePass_EveryFramePinned_ShouldTryThePageAgain(int failingPasses)
    {
        // Arrange
        var (image, pages) = await CaptureAsync(40);
        using var storage = new UndoTestStorage(image: image, poolCapacity: 16);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);
        var pins = pages.Take(16).Select(page => storage.PageManager.GetPage(page)).ToList();
        var failures = new List<Exception>();

        // Act
        for (int pass = 0; pass < failingPasses; pass++)
        {
            try { coordinator.RunVersionPurgePass(default, finishSearch: false); }
            catch (StorageException failure) { failures.Add(failure); }
        }
        bool pending = coordinator.HasVersionSearchWork;
        pins.ForEach(pin => pin.Dispose());
        coordinator.RunVersionPurgePass(default);

        // Assert: three passes that end at the page, then one that skips it and all behind it.
        failures.Count.ShouldBe(Math.Min(failingPasses, 4));
        failures.ShouldAllBe(failure => failure is StorageIOException);
        pending.ShouldBe(failingPasses < 4);
        coordinator.HasVersionSearchWork.ShouldBeFalse();
        pages.Count(page => storage.FreeSpaceMap.IsAllocated(page)).ShouldBe(failingPasses < 4 ? 0 : 24);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A due checkpoint stops a worker's search and not one that has to end")]
    public async Task RunVersionPurgePass_CheckpointRequested_ShouldYieldOrFinishTheSearch()
    {
        // Arrange
        var (image, _) = await CaptureAsync(3);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var blocker = storage.BeginTransaction();
        storage.CheckpointJournalSize = 1;
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();

        // Act
        coordinator.RunVersionPurgePass(default, finishSearch: false).ShouldBe(0);
        bool yielded = coordinator.HasVersionSearchWork && coordinator.VersionStore.PrunableCount == 0;
        coordinator.RunVersionPurgePass(default).ShouldBe(0);
        bool finished = !coordinator.HasVersionSearchWork && coordinator.VersionStore.PrunableCount == 3;
        blocker.Rollback();
        gate.JournalSizeLimit = 0;
        coordinator.Checkpoint(default);

        // Assert
        yielded.ShouldBeTrue();
        finished.ShouldBeTrue();
        coordinator.RunVersionPurgePass(default).ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A waiting writer enters between two holds of the search")]
    public async Task ContinueVersionPurge_WaitingWriter_ShouldEnterBetweenHolds()
    {
        // Arrange
        var (image, pages) = await CaptureAsync(200);

        // Act: the last rounds have compiled code and pages in memory, so the pages end a hold and not the clock.
        var entered = new List<int>();
        for (int round = 0; round < 20; round++) { entered.Add(await EnterDuringSearchAsync(round % 2 == 0)); }

        // Assert: the gate lets a client that runs pass the first waiter six times, so its turn comes after
        // seven holds of 16 pages at the latest.
        entered.ShouldAllBe(found => found >= 1 && found <= 7 * 16);

        async Task<int> EnterDuringSearchAsync(bool afterLongHold)
        {
            using var storage = new UndoTestStorage(image: image);
            await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
            Recover(coordinator);
            foreach (var page in pages) { using var warm = storage.PageManager.GetPage(page); }
            var gate = TransactionCheckpointInterlock.ForStorage(storage);
            if (afterLongHold)
            {
                // The writer then sleeps at once instead of watching the gate, and the search passes it.
                await gate.WaitAsync();
                Thread.Sleep(1);
                gate.Release();
            }

            int found = 0;
            Task<int>? writer = null;
            storage.LocationPacked = () =>
            {
                Interlocked.Increment(ref found);
                writer ??= WaitForGateAsync();
            };
            coordinator.RunVersionPurgePass(default).ShouldBe(200);
            return await writer!;

            async Task<int> WaitForGateAsync()
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try { return Volatile.Read(ref found); }
                finally { gate.Release(); }
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - A thread that waits for the gate enters before the search ends")]
    public async Task ContinueVersionPurge_BlockedThread_ShouldEnterDuringTheSearch()
    {
        // Arrange: a slow page each, so that the search has some hundred holds.
        var (image, _) = await CaptureAsync(250);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        Recover(coordinator);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var started = new ManualResetEventSlim();
        int found = 0;
        storage.LocationPacked = () =>
        {
            if (Interlocked.Increment(ref found) == 5) { started.Set(); }
            long until = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2000;
            while (Stopwatch.GetTimestamp() < until) { Thread.SpinWait(20); }
        };
        int seen = 0;
        var waiter = new Thread(() =>
        {
            started.Wait();
            using var lease = gate.Enter("Test");
            seen = Volatile.Read(ref found);
        });
        waiter.Start();

        // Act
        await coordinator.VersionStore.SearchAsync(int.MaxValue, finish: true, default);
        waiter.Join();

        // Assert
        found.ShouldBe(250);
        seen.ShouldBeInRange(5, 100);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Writers beside the search lose no record and leave no old version")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ContinueVersionPurge_WritersBesideTheSearch_ShouldKeepEveryLiveRecord(int seed)
    {
        // Arrange
        var random = new Random(seed);
        var (image, pages) = await CaptureAsync(120, live: 120);
        using var storage = new UndoTestStorage(image: image);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { SearchVisitLimit = 1 };
        Recover(coordinator);
        var live = pages.Skip(120).Select(page => (Location: UndoTestStorage.Pack(page, 0), Owner: 7UL)).ToList();
        using var turn = new SemaphoreSlim(0);
        var search = Task.Run(async () =>
        {
            // One page beside each statement, so that the search lasts as long as the writers do.
            while (coordinator.HasVersionSearchWork)
            {
                await turn.WaitAsync();
                coordinator.ContinueVersionPurge();
            }
        });

        // Act
        for (int step = 0; step < 300; step++)
        {
            int victim = random.Next(live.Count);
            var (location, _) = live[victim];
            ulong next = (ulong)random.Next(20, 24);
            turn.Release();
            var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            ulong created = await coordinator.ApplyStatementAsync(writer, bracket =>
            {
                var (page, slot) = UndoTestStorage.Unpack(location);
                storage.Update(bracket, location, RecordVersionStamp.WithDeleter(storage.Read(location).Span, writer.Sequence));
                coordinator.VersionStore.RecordTombstoned(writer.Sequence, page, slot);
                var row = storage.Insert(bracket, Large(writer.Sequence, TransactionSequence.None), next);
                coordinator.VersionStore.RecordCreated(writer.Sequence, row.PageId, row.SlotIndex);
                return UndoTestStorage.Pack(row.PageId, row.SlotIndex);
            });
            if (random.Next(3) == 0) { await coordinator.RollbackAsync(writer); }
            else
            {
                await coordinator.CommitAsync(writer);
                live[victim] = (created, next);
            }
            if (step % 25 == 0) { coordinator.RunVersionPurgePass(default, finishSearch: false); }
        }
        await search;
        coordinator.RunVersionPurgePass(default);

        // Assert
        foreach (var (location, owner) in live)
        {
            var (page, slot) = UndoTestStorage.Unpack(location);
            storage.TryReadRecord(page, slot, owner, out var record).ShouldBeTrue();
            RecordVersionStamp.ReadStamps(record.Span).Deleter.ShouldBe(TransactionSequence.None);
        }
        Enumerable.Range(1, (int)storage.PageManager.PageCount - 1).Count(page => HoldsRecord(storage, (PageId)page)).ShouldBe(120);
        coordinator.VersionStore.PrunableCount.ShouldBe(0);
    }

    private static bool HoldsRecord(UndoTestStorage storage, PageId page)
    {
        if (!storage.FreeSpaceMap.IsAllocated(page)) { return false; }
        using var handle = storage.PageManager.GetPage(page);
        return handle.Page.Type == PageType.Data && new SlottedPage(handle.Page).SlotCount != 0;
    }

    // One version per page: first the deleted ones, then the live ones, all of owner 7. The files are
    // checkpointed, so no journal record can repair a page that a test damages.
    private static async Task<((byte[] Data, byte[] Journal) Image, List<PageId> Pages)> CaptureAsync(int deleted, int live = 0, bool unfinished = false)
    {
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var pages = await coordinator.ApplyStatementAsync(writer, bracket => Enumerable.Range(0, deleted + live).Select(index =>
        {
            var row = storage.Insert(bracket, Large(TransactionSequence.None, index < deleted ? writer.Sequence : TransactionSequence.None), 7);
            row.SlotIndex.ShouldBe(0);
            return row.PageId;
        }).ToList());
        await coordinator.CommitAsync(writer);
        TransactionContext? open = null;
        if (unfinished)
        {
            open = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            await coordinator.ApplyStatementAsync(open, bracket =>
            {
                var row = storage.Insert(bracket, Large(open.Sequence, TransactionSequence.None), 8);
                coordinator.VersionStore.RecordCreated(open.Sequence, row.PageId, row.SlotIndex);
                return true;
            });
        }
        coordinator.Checkpoint();
        storage.FlushDurable();
        var image = storage.Capture();
        if (open is not null) { await coordinator.RollbackAsync(open); }
        return (image, pages);
    }

    private static byte[] Large(TransactionSequence writer, TransactionSequence deleter)
    {
        var record = new byte[7000];
        Stamped(writer, deleter, 1).CopyTo(record, 0);
        return record;
    }

    private static void Damage(byte[] data, PageId page) => data[checked((int)((long)page * Page.Size + Page.HeaderSize + 3000))] ^= 0x80;

    private static void Recover(TransactionCoordinator coordinator)
    {
        coordinator.AnalyzeAndScrub();
        coordinator.CompleteRecovery();
    }
}
