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
