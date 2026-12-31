using System;
using System.IO;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// Restoring the pages of a rolled-back bracket needs the device: a page the pool evicted is read
/// back, and the frame it takes may hold a changed page that has to be written first.
/// </summary>
public sealed class StorageRollbackFailureTests
{
    private const int pageCount = 12;

    [Theory(DisplayName = "Cohesion Test [Storage] - Rollback failure: a device that works again in time leaves the storage online with every page restored")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void Rollback_WritesFailAndRecover_ShouldRestoreEveryPage(int failures)
    {
        // Arrange: a bracket that changed more pages than the pool holds.
        using var storage = TornStorage.Create(poolCapacity: 4);
        long[] pages = storage.FillPages(pageCount);
        var bracket = storage.BeginTransaction();
        ChangeAll(storage, bracket, pages);
        storage.DataFaults.FailWrites = failures;

        // Act
        bracket.Rollback();

        // Assert
        storage.DataFaults.FailWrites.ShouldBe(0);
        storage.IsOffline.ShouldBeFalse();
        bracket.IsActive.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
        storage.RetainedPreImageBuffers.ShouldBe(pageCount);
        storage.PreImageBytes.ShouldBe(0);
        ShouldHoldTheCommitted(storage, pages);
        storage.Checkpoint();
        using var next = storage.BeginTransaction();
        ChangeAll(storage, next, pages);
        next.Commit();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Rollback failure: a closed storage gives the same cause at each try")]
    public void Rollback_StorageClosed_ShouldNameTheCauseEachTime()
    {
        // Arrange
        var storage = TornStorage.Create(poolCapacity: 4);
        long[] pages = storage.FillPages(pageCount);
        var bracket = storage.BeginTransaction();
        ChangeAll(storage, bracket, pages);
        storage.Dispose();

        // Act and assert: nothing was restored, so the bracket is as open as before.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Should.Throw<ObjectDisposedException>(bracket.Rollback);
            bracket.IsActive.ShouldBeTrue();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Rollback failure: a device that keeps failing takes the storage offline, ends the bracket and leaves the committed pages to the next open")]
    [InlineData(false)]
    [InlineData(true)]
    public void Rollback_WritesKeepFailing_ShouldGoOfflineAndEndTheBracket(bool dispose)
    {
        // Arrange
        using var storage = TornStorage.Create(poolCapacity: 4);
        long[] pages = storage.FillPages(pageCount);
        var bracket = storage.BeginTransaction();
        ChangeAll(storage, bracket, pages);
        storage.DataFaults.FailWrites = int.MaxValue;

        // Act
        var error = Should.Throw<StorageOfflineException>(dispose ? bracket.Dispose : bracket.Rollback);
        storage.DataFaults.FailWrites = 0;

        // Assert
        error.Cause.ShouldBe(StorageOfflineCause.PageRestore);
        error.Message.ShouldContain("the restore of a rolled-back page kept failing");
        error.InnerException.ShouldBeOfType<IOException>();
        storage.OfflineError.ShouldBeSameAs(error);
        bracket.IsActive.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
        Should.Throw<StorageOfflineException>(storage.BeginTransaction);
        Should.NotThrow(bracket.Dispose);
        storage.RetainedPreImageBuffers.ShouldBe(pageCount);
        storage.PreImageBytes.ShouldBe(0);
        using var reopened = TornStorage.Open(storage.CaptureLive(), checkpointOnOpen: true);
        ShouldHoldTheCommitted(reopened, pages);
        reopened.CountRecords(7).ShouldBe(pageCount);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Rollback failure: a rollback on a storage that is offline keeps the first error and ends the bracket")]
    public void Rollback_StorageAlreadyOffline_ShouldKeepTheFirstError()
    {
        // Arrange: the restore of an evicted page has to write a changed one first.
        using var storage = TornStorage.Create(poolCapacity: 4);
        long[] pages = storage.FillPages(pageCount);
        var bracket = storage.BeginTransaction();
        ChangeAll(storage, bracket, pages);
        storage.TakeOffline(StorageOfflineCause.CheckpointFailures, "a worker gave up", new IOException("last failure"));

        // Act
        var error = Should.Throw<StorageOfflineException>(bracket.Rollback);

        // Assert
        error.Cause.ShouldBe(StorageOfflineCause.CheckpointFailures);
        storage.OfflineError!.Cause.ShouldBe(StorageOfflineCause.CheckpointFailures);
        bracket.IsActive.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Rollback failure: the latch of a structure restored in part refuses every hold, and another rollback on it still ends its bracket")]
    public void EnterRead_AfterAFailedRollback_ShouldThrowTheStorageErrorAndTakeNoHold()
    {
        // Arrange: two brackets changed pages of one structure.
        using var storage = TornStorage.Create(poolCapacity: 4);
        long[] pages = storage.FillPages(pageCount);
        var latch = new StoragePageLatch();
        var other = storage.BeginTransaction();
        Stamp(storage, other, latch, pages[0]);
        var bracket = storage.BeginTransaction();
        foreach (long page in pages[1..]) { Stamp(storage, bracket, latch, page); }
        storage.DataFaults.FailWrites = int.MaxValue;
        latch.EnterRead();
        latch.ExitRead();

        // Act
        var error = Should.Throw<StorageOfflineException>(bracket.Rollback);

        // Assert
        using var token = new CancellationTokenSource();
        foreach (var enter in new Action[] { latch.EnterRead, () => latch.EnterRead(default), () => latch.EnterRead(token.Token), latch.EnterWrite })
        {
            var refusal = Should.Throw<StorageOfflineException>(enter);
            refusal.ShouldNotBeSameAs(error);
            refusal.Cause.ShouldBe(StorageOfflineCause.PageRestore);
            refusal.InnerException.ShouldBeSameAs(error.InnerException);
        }
        latch.IsWriteHeld.ShouldBeFalse();
        Should.Throw<SynchronizationLockException>(latch.ExitRead);
        Should.Throw<StorageOfflineException>(other.Rollback);
        other.IsActive.ShouldBeFalse();
        latch.IsWriteHeld.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
    }

    private static unsafe void Stamp(TornStorage storage, StorageTransaction bracket, StoragePageLatch latch, long page)
    {
        latch.EnterWrite();
        try
        {
            using var handle = storage.OpenPageForWrite(bracket, (PageId)page, latch);
            handle.Page.Pointer[Page.Size - 1] ^= 0xFF;
            handle.MarkDirty();
        }
        finally { latch.ExitWrite(); }
    }

    private static void ChangeAll(TornStorage storage, StorageTransaction bracket, long[] pages)
    {
        foreach (long page in pages)
        {
            storage.Update(bracket, (PageId)page, 0, Enumerable.Repeat((byte)200, 7000).ToArray());
        }
    }

    private static void ShouldHoldTheCommitted(TornStorage storage, long[] pages)
    {
        for (int i = 0; i < pages.Length; i++)
        {
            storage.ReadBytes((PageId)pages[i], 0).ShouldAllBe(value => value == (byte)(i + 1));
        }
    }
}
