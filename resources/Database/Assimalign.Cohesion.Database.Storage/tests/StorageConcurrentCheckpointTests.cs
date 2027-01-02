using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

[Collection(StorageRaceCollection.Name)]
public sealed class StorageConcurrentCheckpointTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(20);

    [Fact(DisplayName = "Cohesion Test [Storage] - BEGIN can cross a piece during an earlier force")]
    public async Task BeginCheckpoint_WhileForcingAnotherPrefix_ShouldReleaseTheGateWithoutWaiting()
    {
        // Arrange
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var point = new CrashPoint
        {
            Flushed = (name, durable) =>
            {
                if (name != "journal" || !durable) { return; }
                entered.Set();
                release.Wait(_timeout).ShouldBeTrue();
            }
        };
        using var storage = TornStorage.Create(point);
        var log = storage.Log;
        var lsn = log.AppendOperation(1, new byte[StorageJournalPieces.Capacity - 38 - 4]);
        var force = DedicatedTestTask.Run(() => log.EnsureDurable(lsn));

        // Act
        Action<CancellationToken> finish;
        try
        {
            entered.Wait(_timeout).ShouldBeTrue();
            finish = await DedicatedTestTask.Run(() => storage.BeginCheckpoint([9])).WaitAsync(_timeout);
            log.AppendCommit(9).ShouldBe(lsn + 2);
            force.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.Set();
            await force.WaitAsync(_timeout);
        }

        // Assert
        finish(default);
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.CheckpointWriters.ShouldBe([9L]);
        reopened.Log.ReadAll().Select(record => record.Lsn).ShouldBe([lsn + 1, lsn + 2]);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Readers and durable writers progress through blocked checkpoint I/O")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_BlockedWriteOrEnd_ShouldLetTheSamePageChange(bool end)
    {
        // Arrange
        var point = new CrashPoint();
        using var storage = TornStorage.Create(point, consistencyChecks: true);
        var (id, slot) = storage.Insert("0000");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        long offset = end ? StorageHeaderPage.Slot1Offset : (long)id * Page.Size;
        storage.DataFaults.OnWriteAt = (offset, () =>
        {
            entered.Set();
            release.Wait(_timeout).ShouldBeTrue();
        });
        int before = point.Writes;
        int flushes = storage.JournalFaults.Flushes + storage.DataFaults.Flushes;
        long retained = storage.JournalLength;
        var finish = storage.BeginCheckpoint([133]);
        storage.JournalBytesSinceCheckpoint.ShouldBe(0);
        storage.JournalBytesRetained.ShouldBe(retained + 46);
        point.Writes.ShouldBe(before);
        (storage.JournalFaults.Flushes + storage.DataFaults.Flushes).ShouldBe(flushes);
        var checkpoint = DedicatedTestTask.Run(() => finish(default));
        try
        {
            // Act
            entered.Wait(_timeout).ShouldBeTrue();
            await DedicatedTestTask.Run(() =>
            {
                storage.Read(id, slot).ShouldBe("0000");
                for (int i = 1; i <= 32; i++)
                {
                    using var tx = storage.BeginTransaction();
                    storage.Update(tx, id, slot, i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
                    tx.Commit();
                }
                storage.Read(id, slot).ShouldBe("0032");
            }).WaitAsync(_timeout);
            storage.JournalBytesSinceCheckpoint.ShouldBeGreaterThan(0);
            storage.JournalBytesRetained.ShouldBeGreaterThan(storage.JournalBytesSinceCheckpoint);
        }
        finally
        {
            release.Set();
            await checkpoint.WaitAsync(_timeout);
        }

        // Assert
        point.Log.Skip(before).Count(write => write == $"data Write {(long)id * Page.Size} {Page.Size}").ShouldBe(1);
        storage.JournalBytesRetained.ShouldBe(storage.JournalBytesSinceCheckpoint);
        storage.Log.ReadAll().Count(record => record.Type == JournalRecordType.FullPageImage).ShouldBe(1);
        storage.DirtyPageCount.ShouldBe(1);
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.Read(id, slot).ShouldBe("0032");
        reopened.CheckpointWriters.ShouldBe([133L]);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - A large durable checkpoint flushes in portions and still fences the final partial batch")]
    [InlineData(StorageCommitDurability.Synchronous, 3)]
    [InlineData(StorageCommitDurability.None, 2)]
    public void Checkpoint_MoreThanOnePortion_ShouldFlushTheRemainderBeforeTheSlot(StorageCommitDurability mode, int flushes)
    {
        // Arrange
        using var storage = TornStorage.Create(poolCapacity: 550, journalWriteThrough: false,
            dataWriteThrough: false, durability: mode);
        storage.FillPages(513);
        int before = storage.DataFaults.Flushes;

        // Act
        storage.Checkpoint([]);

        // Assert. A partial batch always needs the last barrier, then the slot has its own.
        (storage.DataFaults.Flushes - before).ShouldBe(flushes);
        storage.DirtyPageCount.ShouldBe(0);
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.CountRecords(7).ShouldBe(513);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A canceled WRITE retains the old prefix through a header-only flush")]
    public void Checkpoint_CancelBeforeWrite_ShouldRetainBothIntervalsUntilRetry()
    {
        using var storage = TornStorage.Create();
        storage.Checkpoint([11]);
        long durable = storage.HeaderState.RedoLsn;
        storage.Insert("first");
        var abort = storage.BeginCheckpoint([22]);
        storage.Insert("second");
        Should.Throw<OperationCanceledException>(() => abort(new CancellationToken(canceled: true)));
        storage.FlushHeader();

        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.HeaderState.RedoLsn.ShouldBe(durable);
        reopened.CheckpointWriters.ShouldBe([11L]);
        reopened.Log.GetRecoverySummary().Sequences.ShouldNotContain(22L);
        reopened.ScanText().ShouldBe(["first", "second"]);
        storage.Checkpoint([33]);
        using var afterRetry = TornStorage.Open(storage.CaptureDurable());
        afterRetry.CheckpointWriters.ShouldBe([33L]);
        afterRetry.ScanText().ShouldBe(["first", "second"]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Another BEGIN is refused until the first checkpoint has ended")]
    public void BeginCheckpoint_CompletionPending_ShouldKeepTheFirstPoint()
    {
        // Arrange
        using var storage = TornStorage.Create();
        storage.Insert("first");
        var finish = storage.BeginCheckpoint([11]);
        storage.Insert("second");

        // Act
        var refusal = Record.Exception(() => storage.BeginCheckpoint([22]));

        // Assert. The first checkpoint still ends at its own point, and the next one may begin.
        refusal.ShouldBeOfType<StorageTransactionException>();
        finish(default);
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.CheckpointWriters.ShouldBe([11L]);
        reopened.ScanText().ShouldBe(["first", "second"]);
        storage.BeginCheckpoint([22])(default);
        using var afterNext = TornStorage.Open(storage.CaptureDurable());
        afterNext.CheckpointWriters.ShouldBe([22L]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Close excludes adopted brackets and reservations during slot publication")]
    public async Task Dispose_ClosingSlot_ShouldRefuseLateAdoption()
    {
        // Arrange
        var storage = TornStorage.Create();
        long reserved = storage.ReserveTransactionSequence();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        storage.DataFaults.OnWriteAt = (StorageHeaderPage.Slot1Offset, () =>
        {
            entered.Set();
            release.Wait(_timeout).ShouldBeTrue();
        });

        // Act
        var close = DedicatedTestTask.Run(storage.Dispose);
        try
        {
            entered.Wait(_timeout).ShouldBeTrue();

            // Assert
            Should.Throw<ObjectDisposedException>(() => storage.BeginTransaction(reserved));
            Should.Throw<ObjectDisposedException>(() => storage.ReserveTransactionSequence());
        }
        finally
        {
            release.Set();
            await close.WaitAsync(_timeout);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Close joins a checkpoint and does not let queued work write later")]
    public async Task Dispose_BlockedWrite_ShouldJoinTheWorkerAndPublishItsOwnPoint()
    {
        var point = new CrashPoint();
        var storage = TornStorage.Create(point);
        var (id, _) = storage.Insert("row");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        storage.DataFaults.OnWriteAt = ((long)id * Page.Size, () =>
        {
            entered.Set();
            release.Wait(_timeout).ShouldBeTrue();
        });
        var finish = storage.BeginCheckpoint([12]);
        var worker = DedicatedTestTask.Run(() => Record.Exception(() => finish(default)));
        entered.Wait(_timeout).ShouldBeTrue();
        var close = DedicatedTestTask.Run(storage.Dispose);
        try
        {
            SpinWait.SpinUntil(() => storage.Closing, _timeout).ShouldBeTrue();
            close.IsCompleted.ShouldBeFalse();
        }
        finally { release.Set(); }
        (await worker.WaitAsync(_timeout)).ShouldBeOfType<OperationCanceledException>();
        await close.WaitAsync(_timeout);
        int writes = point.Writes;
        finish(default);
        point.Writes.ShouldBe(writes);
        var image = storage.CaptureDurable();
        image.Journal.Length.ShouldBe(StorageJournalPieces.HeaderSize + 38);
        using var reopened = TornStorage.Open(image);
        reopened.CheckpointWriters.ShouldBeEmpty();
        reopened.ScanText().ShouldBe(["row"]);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Missing or foreign checkpoint refuses open before any write")]
    public void Open_MismatchedRedo_ShouldRefuseWithoutChangingFiles()
    {
        using var original = TornStorage.Create();
        using var foreign = TornStorage.Create();
        original.Insert("one");
        foreign.Insert("two");
        original.Checkpoint([7]);
        foreign.Checkpoint([8]);
        foreign.HeaderState.RedoLsn.ShouldBe(original.HeaderState.RedoLsn);
        var image = original.CaptureDurable();
        foreach (var bytes in new[] { Array.Empty<byte>(), foreign.CaptureDurable().Journal, image.Journal[..512] })
        {
            using var data = new CrashSimulationStream(image.Data, writeThrough: true);
            using var journal = new CrashSimulationStream(bytes, writeThrough: true);
            Should.Throw<StorageCorruptionException>(() => TornStorage.Open(data, journal));
            data.CaptureLive().ShouldBe(image.Data);
            journal.CaptureLive().ShouldBe(bytes);
            data.FlushCount.ShouldBe(0);
            journal.FlushCount.ShouldBe(0);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - BEGIN holds the complete writer list even across pieces and drains")]
    [InlineData(0)]
    [InlineData(406)]
    [InlineData(407)]
    [InlineData(1500)]
    [InlineData(140000)]
    public void Checkpoint_LargeWriterList_ShouldSurviveFlushAndNonIdleClose(int count)
    {
        // Arrange
        var storage = TornStorage.Create();
        long[] writers = [.. Enumerable.Range(500, count).Select(value => (long)value)];
        storage.Insert("first");

        // Act
        storage.Checkpoint(writers);
        var published = storage.HeaderState;
        var extent = storage.CaptureLive().Data.Length;
        storage.FlushHeader();
        var bracket = storage.BeginTransaction();
        storage.Dispose();

        // Assert
        var images = storage.CaptureDurable();
        images.Data.Length.ShouldBe(extent);
        using var reopened = TornStorage.Open(images);
        reopened.CheckpointWriters.ShouldBe(writers);
        reopened.HeaderState.RedoLsn.ShouldBe(published.RedoLsn);
        using var later = reopened.BeginTransaction();
        later.Sequence.ShouldBeGreaterThan(bracket.Sequence);
        reopened.ScanText().ShouldBe(["first"]);
    }
}
