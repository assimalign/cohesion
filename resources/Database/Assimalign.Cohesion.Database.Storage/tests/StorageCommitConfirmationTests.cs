using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Storage.Tests;

/// <summary>
/// Checks a storage bracket's own confirmation against its journal, page locks and failure events.
/// </summary>
[Collection(nameof(StorageEventSourceCollection))]
public sealed class StorageCommitConfirmationTests
{
    /// <summary>
    /// A waiting commit establishes the prefix. Two deferred brackets must count together,
    /// including the frames that have left the append buffer without a durable flush.
    /// </summary>
    /// <param name="mode">The policy for the confirmation.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - ConfirmPendingCommits waits once at the exact journal byte limit")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    public void ConfirmPendingCommits_ExactLimit_ShouldConfirmThroughLastRecordOnce(StorageCommitDurability mode)
    {
        // Arrange
        using var storage = TornStorage.Create(journalWriteThrough: false, journalDurableFlushesOnly: true, durability: mode);
        storage.GroupCommitWindow = TimeSpan.Zero;
        storage.Insert("confirmed");
        var journal = storage.Log;
        long prefix = journal.Length;
        long durable = journal.DurableLsn;
        using (var first = storage.BeginTransaction())
        {
            storage.Insert(first, "first");
            first.Commit(awaitDurability: false);
        }
        journal.Flush(forceDurable: false);
        using (var second = storage.BeginTransaction())
        {
            storage.Insert(second, "second");
            second.Commit(awaitDurability: false);
        }
        long last = journal.LastLsn;
        long limit = journal.Length - prefix;
        int flushes = storage.JournalFaults.Flushes;
        int groups = 0;
        storage.OnCommitPending = () =>
        {
            if (storage.FlushPendingCommits()) { groups++; }
        };

        // Act
        storage.ConfirmPendingCommits(limit + 1);
        storage.JournalFaults.Flushes.ShouldBe(flushes);
        journal.DurableLsn.ShouldBe(durable);
        journal.PendingBytes.ShouldBe(limit);
        groups.ShouldBe(0);
        storage.ConfirmPendingCommits(limit);
        journal.DurableLsn.ShouldBe(last);
        storage.ConfirmPendingCommits(1);

        // Assert
        journal.LastLsn.ShouldBe(last);
        journal.PendingBytes.ShouldBe(0);
        storage.JournalFaults.Flushes.ShouldBe(flushes + 1);
        JournalImage.Frames(storage.CaptureDurable().Journal).Sum(frame => (long)frame.Length).ShouldBe(journal.Length);
        groups.ShouldBe(mode == StorageCommitDurability.Grouped ? 1 : 0);
    }

    /// <summary>
    /// A non-durable storage leaves even a full budget in the append buffer.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - ConfirmPendingCommits under None skips both the drain and the sync")]
    public void ConfirmPendingCommits_NonDurable_ShouldLeaveJournalBuffered()
    {
        // Arrange
        using var storage = TornStorage.Create(durability: StorageCommitDurability.None);
        using var transaction = storage.BeginTransaction();
        transaction.Commit(awaitDurability: false);
        var journal = storage.Log;
        int flushes = storage.JournalFaults.Flushes;
        long written = journal.WrittenLsn;
        written.ShouldBeLessThan(journal.LastLsn);

        // Act
        storage.ConfirmPendingCommits(1);

        // Assert
        journal.WrittenLsn.ShouldBe(written);
        journal.PendingBytes.ShouldBe(journal.Length);
        storage.JournalFaults.Flushes.ShouldBe(flushes);
    }

    /// <summary>
    /// Invalid limits are rejected before any pending commit can reach the medium.
    /// </summary>
    /// <param name="limit">A nonpositive byte limit.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - ConfirmPendingCommits rejects nonpositive limits")]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void ConfirmPendingCommits_NonpositiveLimit_ShouldRefuseWithoutFlushing(long limit)
    {
        // Arrange
        using var storage = TornStorage.Create();
        using var transaction = storage.BeginTransaction();
        transaction.Commit(awaitDurability: false);
        int flushes = storage.JournalFaults.Flushes;

        // Act
        var error = Should.Throw<ArgumentOutOfRangeException>(() => storage.ConfirmPendingCommits(limit));

        // Assert
        error.ParamName.ShouldBe("byteLimit");
        storage.JournalFaults.Flushes.ShouldBe(flushes);
        storage.IsOffline.ShouldBeFalse();
    }

    /// <summary>
    /// The caller sees the unconfirmed outcome. Other callers see the latched offline refusal.
    /// </summary>
    /// <param name="mode">The policy for the failed confirmation.</param>
    /// <param name="notification">Fail the group notification before the journal can flush.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - ConfirmPendingCommits fences an unconfirmed journal prefix on failure")]
    [InlineData(StorageCommitDurability.Synchronous, false)]
    [InlineData(StorageCommitDurability.Grouped, false)]
    [InlineData(StorageCommitDurability.Grouped, true)]
    public void ConfirmPendingCommits_WaitFails_ShouldFenceAndReportUnconfirmed(StorageCommitDurability mode, bool notification)
    {
        // Arrange
        using var storage = TornStorage.Create(durability: mode);
        storage.GroupCommitWindow = TimeSpan.Zero;
        using var transaction = storage.BeginTransaction();
        storage.Insert(transaction, "pending");
        transaction.Commit(awaitDurability: false);
        long pending = storage.Log.Length;
        var fault = new IOException();
        if (notification) { storage.OnCommitPending = () => throw fault; }
        else { storage.JournalFaults.NextDurableFlushFailure = fault; }

        // Act
        var failure = Should.Throw<StorageOfflineException>(() => storage.ConfirmPendingCommits(pending));

        // Assert
        storage.IsOffline.ShouldBeTrue();
        storage.OfflineError.ShouldNotBeNull().CommitRecordWritten.ShouldBeFalse();
        failure.CommitRecordWritten.ShouldBeTrue();
        failure.InnerException.ShouldBeSameAs(fault);
        storage.Log.PendingBytes.ShouldBe(pending);
        storage.Log.DurableLsn.ShouldBeLessThan(transaction.CommitRecordLsn);
        storage.JournalFaults.FailedFlushes.ShouldBe(notification ? 0 : 1);
    }

    /// <summary>
    /// A notification from the append itself or a failure while ending the bracket
    /// must leave the committed image for recovery.
    /// </summary>
    /// <param name="inline">Whether to request inline confirmation.</param>
    /// <param name="failAtFree">Whether the failure comes from a pending page release.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - Commit after append fences the storage and releases the bracket on any failure")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Commit_PostAppendFailure_ShouldFenceAndRecoverCommittedChanges(bool inline, bool failAtFree)
    {
        // Arrange
        string name = "commit-" + Guid.NewGuid().ToString("N");
        using var events = new EventSourceRecorder(StorageEventSource.Log, EventLevel.Error);
        using var storage = TornStorage.Create(name: name);
        var row = storage.Insert("before");
        var release = (PageId)storage.FillPages(1)[0];
        using var transaction = storage.BeginTransaction();
        storage.Update(transaction, row.PageId, row.SlotIndex, "after!");
        var fault = new InvalidOperationException("Commit hook failed.");
        long observed = 0;
        void Fail()
        {
            // Make the commit survive the simulated crash even for a deferred bracket.
            observed = storage.Log.LastLsn;
            storage.Log.EnsureDurable(observed);
            throw fault;
        }
        if (failAtFree)
        {
            storage.Delete(transaction, release, 0);
            storage.FreeSpaceMap.Freed = _ => Fail();
        }
        else
        {
            // The update touches one page. Rearm after its delta for the commit frame.
            storage.CheckpointJournalSize = 1;
            storage.OnCheckpointNeeded = () => storage.OnCheckpointNeeded = Fail;
        }

        // Act
        var failure = Should.Throw<StorageOfflineException>(() => transaction.Commit(inline));

        // Assert
        failure.CommitRecordWritten.ShouldBeTrue();
        failure.InnerException.ShouldBeSameAs(fault);
        storage.IsOffline.ShouldBeTrue();
        storage.OfflineError.ShouldNotBeNull().CommitRecordWritten.ShouldBeFalse();
        observed.ShouldBeGreaterThan(0);
        transaction.CommitRecordLsn.ShouldBe(observed);
        transaction.IsActive.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
        storage.IsPageWriteLocked(row.PageId).ShouldBeFalse();
        storage.IsPageWriteLocked(release).ShouldBeFalse();
        transaction.Dispose();
        var images = storage.CaptureDurable();
        storage.Dispose();
        var reported = events.Events.Where(e => e.EventId == 11 && Equals(e.Payload![0], name)).ShouldHaveSingleItem();
        reported.Payload.ShouldBe([name, transaction.Sequence, observed, fault.Message]);
        using var reopened = TornStorage.Open(images);
        reopened.Read(row.PageId, row.SlotIndex).ShouldBe("after!");
        reopened.CountRecords(7).ShouldBe(failAtFree ? 0 : 1);
    }

    /// <summary>
    /// A notification on a page delta precedes the commit record, so disposal still rolls back.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - Commit rolls back after a page record notification fails")]
    public void Commit_PageNotificationFailed_ShouldAllowRollback()
    {
        // Arrange
        using var storage = TornStorage.Create();
        var row = storage.Insert("before");
        using var transaction = storage.BeginTransaction();
        storage.Update(transaction, row.PageId, row.SlotIndex, "after!");
        var fault = new InvalidOperationException("Page hook failed.");
        storage.CheckpointJournalSize = 1;
        storage.OnCheckpointNeeded = () => throw fault;

        // Act
        var failure = Should.Throw<InvalidOperationException>(() => transaction.Commit());

        // Assert
        failure.ShouldBeSameAs(fault);
        storage.Log.ReadAll()[^1].Type.ShouldBe(JournalRecordType.PageDelta);
        storage.IsOffline.ShouldBeFalse();
        transaction.CommitRecordLsn.ShouldBe(0);
        transaction.IsActive.ShouldBeTrue();
        transaction.Dispose();
        storage.HasActiveTransactions.ShouldBeFalse();
        storage.IsPageWriteLocked(row.PageId).ShouldBeFalse();
        storage.Read(row.PageId, row.SlotIndex).ShouldBe("before");
        using var reopened = TornStorage.Open(storage.CaptureDurable());
        reopened.Read(row.PageId, row.SlotIndex).ShouldBe("before");
    }

    /// <summary>
    /// A flagged outcome must retain an actual offline failure.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - CommitUnconfirmed requires an offline failure")]
    public void CommitUnconfirmed_NullOfflineError_ShouldRefuse()
    {
        // Act
        var failure = Should.Throw<ArgumentNullException>(() => StorageOfflineException.CommitUnconfirmed(null!));

        // Assert
        failure.ParamName.ShouldBe("offline");
    }

    /// <summary>
    /// A pending or aborted transaction cannot confirm an unrelated record.
    /// </summary>
    /// <param name="rollback">Whether to roll back before asking for confirmation.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - ConfirmCommit rejects a bracket without a commit record")]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfirmCommit_NoCommitRecord_ShouldRejectWithoutFlushing(bool rollback)
    {
        // Arrange
        using var storage = TornStorage.Create();
        using var transaction = storage.BeginTransaction();
        storage.Insert(transaction, "pending");
        if (rollback) { transaction.Rollback(); }
        long lsn = storage.Log.LastLsn;
        int flushes = storage.JournalFaults.Flushes;

        // Act
        var error = Should.Throw<StorageTransactionException>(transaction.ConfirmCommit);

        // Assert
        error.Message.ShouldContain("no commit record", Case.Sensitive);
        transaction.IsActive.ShouldBe(!rollback);
        storage.Log.LastLsn.ShouldBe(lsn);
        storage.JournalFaults.Flushes.ShouldBe(flushes);
        storage.IsOffline.ShouldBeFalse();
    }

    /// <summary>
    /// The first confirmation drains a deferred record, with a durable flush only in durable modes.
    /// </summary>
    /// <param name="mode">The policy the confirmation uses.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - ConfirmCommit drains a disposed bracket once under the selected policy")]
    [InlineData(StorageCommitDurability.None)]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    public void ConfirmCommit_DisposedBracket_ShouldDrainOnce(StorageCommitDurability mode)
    {
        // Arrange
        using var storage = TornStorage.Create(journalWriteThrough: false, journalDurableFlushesOnly: true, durability: mode);
        storage.GroupCommitWindow = TimeSpan.Zero;
        int pending = 0;
        storage.OnCommitPending = () => pending++;
        var transaction = storage.BeginTransaction();
        storage.Insert(transaction, "confirmed");
        int flushes = storage.JournalFaults.Flushes;
        transaction.Commit(awaitDurability: false);
        transaction.Dispose();
        long lsn = transaction.CommitRecordLsn;
        storage.Log.WrittenLsn.ShouldBeLessThan(lsn);
        storage.JournalFaults.Flushes.ShouldBe(flushes);
        var durable = storage.CaptureDurable().Journal;

        // Act
        transaction.ConfirmCommit();
        transaction.ConfirmCommit();

        // Assert
        storage.Log.LastLsn.ShouldBe(lsn);
        storage.Log.WrittenLsn.ShouldBe(lsn);
        storage.JournalFaults.Flushes.ShouldBe(flushes + 1);
        pending.ShouldBe(mode == StorageCommitDurability.Grouped ? 1 : 0);
        if (mode == StorageCommitDurability.None)
        {
            storage.Log.DurableLsn.ShouldBeLessThan(lsn);
            storage.CaptureDurable().Journal.ShouldBe(durable);
            storage.CaptureLive().Journal.Length.ShouldBeGreaterThan(durable.Length);
        }
        else
        {
            storage.Log.DurableLsn.ShouldBe(lsn);
            storage.CaptureDurable().Journal.ShouldBe(storage.CaptureLive().Journal);
        }
    }

    /// <summary>
    /// Both confirmations adopt the policy set after append and finish on the same group flush.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Storage] - ConfirmCommit on two threads shares one flush across a durability change")]
    public async Task ConfirmCommit_ConcurrentWaiters_ShouldShareOneGroupFlushAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var storage = TornStorage.Create();
        var transaction = storage.BeginTransaction();
        storage.Insert(transaction, "group");
        transaction.Commit(awaitDurability: false);
        transaction.Dispose();
        int flushes = storage.JournalFaults.Flushes;
        storage.CommitDurability = StorageCommitDurability.Grouped;
        storage.GroupCommitWindow = TimeSpan.FromMinutes(1);
        using var pending = new CountdownEvent(2);
        storage.OnCommitPending = () => pending.Signal();

        // Act
        Task first = DedicatedTestTask.Run(transaction.ConfirmCommit, timeout.Token);
        Task second = DedicatedTestTask.Run(transaction.ConfirmCommit, timeout.Token);
        try
        {
            pending.Wait(timeout.Token);
            storage.CommitDurability = StorageCommitDurability.Synchronous;
            storage.JournalFaults.Flushes.ShouldBe(flushes);
            storage.FlushPendingCommits().ShouldBeTrue();
            await Task.WhenAll(first, second).WaitAsync(timeout.Token);
        }
        finally
        {
            storage.OnCommitPending = null;
        }

        // Assert
        storage.Log.DurableLsn.ShouldBe(transaction.CommitRecordLsn);
        storage.JournalFaults.Flushes.ShouldBe(flushes + 1);
        storage.HasActiveTransactions.ShouldBeFalse();
    }

    /// <summary>
    /// Confirmation consults the bracket's exact LSN even when the group gate missed a direct flush.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Storage] - ConfirmCommit accepts its durable prefix after a later offline failure")]
    public void ConfirmCommit_LaterOfflineFailure_ShouldAcceptOnlyTheDurableRecord()
    {
        // Arrange
        using var storage = TornStorage.Create(durability: StorageCommitDurability.Grouped);
        using var first = storage.BeginTransaction();
        storage.Insert(first, "first");
        first.Commit(awaitDurability: false);
        storage.Log.EnsureDurable(first.CommitRecordLsn);
        using var second = storage.BeginTransaction();
        storage.Insert(second, "second");
        second.Commit(awaitDurability: false);
        storage.TakeOffline(StorageOfflineCause.CheckpointFailures, "checkpoint", new IOException()).ShouldBeTrue();
        int pending = 0;
        storage.OnCommitPending = () => pending++;
        int flushes = storage.JournalFaults.Flushes;
        var image = storage.CaptureLive().Journal;

        // Act
        first.ConfirmCommit();
        pending.ShouldBe(0);
        var failure = Should.Throw<StorageOfflineException>(second.ConfirmCommit);

        // Assert
        failure.CommitRecordWritten.ShouldBeTrue();
        storage.Log.DurableLsn.ShouldBe(first.CommitRecordLsn);
        storage.JournalFaults.Flushes.ShouldBe(flushes);
        storage.CaptureLive().Journal.ShouldBe(image);
    }

    /// <summary>
    /// Page locks span the inline wait and end before a deferred confirmation.
    /// </summary>
    /// <param name="inline">Whether the commit waits before returning.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - Commit holds page locks through inline confirmation only")]
    [InlineData(false)]
    [InlineData(true)]
    public void Commit_CompetingPageWriter_ShouldRetainLocksOnlyForInlineWait(bool inline)
    {
        // Arrange
        using var storage = TornStorage.Create(durability: StorageCommitDurability.Grouped);
        storage.GroupCommitWindow = TimeSpan.Zero;
        using var transaction = storage.BeginTransaction();
        var location = storage.Insert(transaction, "page");
        using var competitor = storage.BeginTransaction();
        int flushes = storage.JournalFaults.Flushes;
        int attempts = 0;
        bool refused = false;
        storage.OnCommitPending = () =>
        {
            attempts++;
            try { using var page = storage.OpenPageForWrite(competitor, location.PageId); }
            catch (StorageTransactionException) { refused = true; }
        };

        // Act
        transaction.Commit(awaitDurability: inline);
        transaction.ConfirmCommit();

        // Assert
        attempts.ShouldBe(1);
        refused.ShouldBe(inline);
        storage.JournalFaults.Flushes.ShouldBe(flushes + 1);
        using var released = storage.OpenPageForWrite(competitor, location.PageId);
    }

    /// <summary>
    /// A failure after append fences the storage, including a failure outside the journal.
    /// </summary>
    /// <param name="mode">The policy whose drain, flush or notification fails.</param>
    [Theory(DisplayName = "Cohesion Test [Storage] - ConfirmCommit reports its own sequence and commit LSN on failure")]
    [InlineData(StorageCommitDurability.None)]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    public void ConfirmCommit_WaitFails_ShouldFenceAndReportOnlyItsOwnRecord(StorageCommitDurability mode)
    {
        // Arrange
        string name = "confirm-" + Guid.NewGuid().ToString("N");
        using var events = new EventSourceRecorder(StorageEventSource.Log, EventLevel.Error);
        using var storage = TornStorage.Create(durability: mode, name: name);
        using var transaction = storage.BeginTransaction();
        storage.Insert(transaction, "pending");
        transaction.Commit(awaitDurability: false);
        using var later = storage.BeginTransaction();
        later.Commit(awaitDurability: false);
        later.CommitRecordLsn.ShouldBeGreaterThan(transaction.CommitRecordLsn);
        int flushes = storage.JournalFaults.Flushes;
        var signalFailure = new InvalidOperationException("Commit notification failed.");
        if (mode == StorageCommitDurability.None) { storage.JournalFaults.FailNextWrite(); }
        else if (mode == StorageCommitDurability.Grouped) { storage.OnCommitPending = () => throw signalFailure; }
        else { storage.JournalFaults.FailNextFlush(); }

        // Act
        var failure = Should.Throw<StorageOfflineException>(transaction.ConfirmCommit);
        storage.OnCommitPending = null;
        var refusal = Should.Throw<StorageOfflineException>(() => storage.EnsureCommitDurable(transaction.CommitRecordLsn));

        // Assert
        failure.CommitRecordWritten.ShouldBeTrue();
        refusal.CommitRecordWritten.ShouldBeFalse();
        storage.IsOffline.ShouldBeTrue();
        storage.OfflineError.ShouldNotBeNull().CommitRecordWritten.ShouldBeFalse();
        failure.InnerException.ShouldBeSameAs(refusal.InnerException);
        if (mode == StorageCommitDurability.Grouped) { failure.InnerException.ShouldBeSameAs(signalFailure); }
        else { failure.InnerException.ShouldBeOfType<IOException>(); }
        storage.JournalFaults.Flushes.ShouldBe(flushes);
        storage.JournalFaults.FailedFlushes.ShouldBe(mode == StorageCommitDurability.Synchronous ? 1 : 0);
        var reported = events.Events.Where(e => e.EventId == 11 && Equals(e.Payload![0], name)).ShouldHaveSingleItem();
        reported.Payload.ShouldBe([name, transaction.Sequence, transaction.CommitRecordLsn, failure.InnerException!.Message]);
    }
}
