using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Fault-injection tests of the shared coordinator's rollback against real record pages, a real
/// write-ahead journal and the real lock manager (#1226): whatever fails or is canceled once a
/// rollback starts, the transaction ends, no lock outlives the undo of its versions, and the next
/// writer proceeds. Recovery classifies a writer whose abort record is missing as aborted.
/// </summary>
public partial class TransactionCoordinatorRollbackTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);
    private static readonly LockResource _row = LockResource.Entry(7, 7);

    /// <summary>The awaits inside the record-space undo a caller's token used to reach.</summary>
    public enum UndoAwait
    {
        /// <summary>The wait for the statement apply gate another statement holds.</summary>
        ApplyGate,

        /// <summary>The undo of an index entry.</summary>
        IndexUndo,
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a journal that rejects the abort record releases the writer for the next one")]
    public async Task RollbackAsync_JournalRejectsAbortRecord_ShouldReleaseWriterForTheNextOne()
    {
        // Arrange
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var abortRecords = new AbortRecordProbe(coordinator);
        var writer = await BeginWriterAsync(coordinator, storage);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        abortRecords.FailRollbackRecords = true;

        // Act
        await coordinator.RollbackAsync(writer);

        // Assert: the abort record was lost, and the rollback still ended everything.
        abortRecords.RejectedRollbacks.ShouldBe([(long)writer.Sequence.Value]);
        writer.State.ShouldBe(TransactionState.RolledBack);
        coordinator.GetOpenContexts().ShouldBe([next]);
        coordinator.Manager.OldestActive.ShouldBe(next.Sequence);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        RecordCount(storage).ShouldBe(0);
        await waiting.WaitAsync(_timeout);

        // The undo completed, so later checkpoints stop carrying the writer; the next
        // transaction has applied nothing yet, and a reader is never listed (#1242).
        Checkpoint(coordinator).ShouldBeEmpty();

        // The next writer proceeds to a commit.
        abortRecords.FailRollbackRecords = false;
        await InsertAsync(coordinator, storage, next);
        await coordinator.CommitAsync(next);
        RecordCount(storage).ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a token canceled at an await of the undo does not stop it")]
    [InlineData(UndoAwait.ApplyGate)]
    [InlineData(UndoAwait.IndexUndo)]
    public async Task RollbackAsync_TokenCanceledDuringUndo_ShouldRunToCompletion(UndoAwait step)
    {
        // Arrange
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var index = new BlockingIndex();
        var writer = await BeginWriterAsync(coordinator, storage, step == UndoAwait.IndexUndo ? index : null);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        var holder = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? heldStatement = null;
        if (step == UndoAwait.ApplyGate)
        {
            // Another statement holds the apply gate the undo must wait for.
            var gateHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            heldStatement = coordinator.ApplyStatementAsync<int>(holder, async _ =>
            {
                gateHeld.TrySetResult();
                await releaseGate.Task.ConfigureAwait(false);
                return 0;
            }).AsTask();
            await gateHeld.Task.WaitAsync(_timeout);
        }

        using var canceled = new CancellationTokenSource();

        // Act: cancel while the undo waits at the step, then let the step finish.
        var rollback = coordinator.RollbackAsync(writer, canceled.Token).AsTask();
        try
        {
            if (step == UndoAwait.IndexUndo)
            {
                await index.Entered.WaitAsync(_timeout);
            }

            canceled.Cancel();
        }
        finally
        {
            releaseGate.TrySetResult();
            index.Release();
        }

        await rollback.WaitAsync(_timeout);
        if (heldStatement is not null)
        {
            await heldStatement.WaitAsync(_timeout);
        }

        // Assert
        writer.State.ShouldBe(TransactionState.RolledBack);
        index.Tokens.ShouldAllBe(token => !token.CanBeCanceled);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        coordinator.GetOpenContexts().ShouldNotContain(writer);
        RecordCount(storage).ShouldBe(0);
        await waiting.WaitAsync(_timeout);
        await InsertAsync(coordinator, storage, next);
        await coordinator.CommitAsync(next);
        await coordinator.CommitAsync(holder);
        RecordCount(storage).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a failed undo holds the writer's locks and visibility until the purge pass completes it")]
    public async Task RollbackAsync_UndoFails_ShouldHoldLocksAndVisibilityUntilThePurgePassCompletesIt()
    {
        // Arrange
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var abortRecords = new AbortRecordProbe(coordinator);
        var index = new FailingIndex(failures: 1);
        var writer = await BeginWriterAsync(coordinator, storage, index);
        var location = storage.PackLocation(storage.LastInserted.PageId, storage.LastInserted.SlotIndex);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();

        // Act
        await coordinator.RollbackAsync(writer);

        // Assert: the caller's transaction is over...
        writer.State.ShouldBe(TransactionState.RolledBack);
        coordinator.GetOpenContexts().ShouldBe([next]);

        // ...but its version is still on the page, hidden from every snapshot because the writer
        // still counts as in flight; its lock is held; checkpoints keep classifying it; and its
        // abort record waits for the undo.
        RecordCount(storage).ShouldBe(1);
        var (pageId, slotIndex) = storage.UnpackLocation(location);
        RecordVersionStamp.ReadStamps(storage.Read(pageId, slotIndex).Span).Writer.ShouldBe(writer.Sequence);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBe([writer.Sequence.Value]);
        coordinator.Manager.OldestActive.ShouldBe(writer.Sequence);
        var probe = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        probe.Snapshot.IsVisible(writer.Sequence).ShouldBeFalse();
        (await coordinator.VersionStore.GetVisibleVersionAsync(0, location, probe.Snapshot)).ShouldBeNull();
        waiting.IsCompleted.ShouldBeFalse();
        Checkpoint(coordinator).ShouldContain((long)writer.Sequence.Value);
        abortRecords.AppendedRollbacks.ShouldNotContain((long)writer.Sequence.Value);

        // Act: the version-purge pass retries the undo.
        long undone = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert: undone, recorded, and released.
        undone.ShouldBe(2);
        RecordCount(storage).ShouldBe(0);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        abortRecords.AppendedRollbacks.ShouldContain((long)writer.Sequence.Value);
        await waiting.WaitAsync(_timeout);
        coordinator.Manager.OldestActive.ShouldBe(next.Sequence);
        Checkpoint(coordinator).ShouldNotContain((long)writer.Sequence.Value);
        coordinator.RunVersionPurgePass(CancellationToken.None).ShouldBe(0);
        await coordinator.CommitAsync(probe);
        await InsertAsync(coordinator, storage, next);
        await coordinator.CommitAsync(next);
    }

    /// <summary>
    /// A version whose page cannot be read is not a reclaimed version (#1342). The undo fails
    /// instead of skipping it, so the writer stays in flight and hidden until the purge pass
    /// undoes it. Before the fix the undo read the failure as "the slot is gone, nothing to undo"
    /// and released the writer with its version still on the page: once the page read again,
    /// every snapshot read the rolled-back write as committed.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a version page that cannot be read keeps the writer hidden until the purge pass undoes it (#1342)")]
    public async Task RollbackAsync_VersionPageMalformed_ShouldKeepTheWriterHiddenUntilThePurgePassUndoesIt()
    {
        // Arrange: the writer's version, then its slot entry made to address bytes past the page.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage);
        var (pageId, slotIndex) = storage.LastInserted;
        var location = storage.PackLocation(pageId, slotIndex);
        byte[] slotEntry = MalformSlotEntry(storage, pageId, slotIndex);

        // Act
        await coordinator.RollbackAsync(writer);
        var probe = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        Exception? unreadable = null;
        try
        {
            await coordinator.VersionStore.GetVisibleVersionAsync(0, location, probe.Snapshot);
        }
        catch (Exception exception)
        {
            unreadable = exception;
        }

        RestoreSlotEntry(storage, pageId, slotIndex, slotEntry);
        bool writerVisible = probe.Snapshot.IsVisible(writer.Sequence);
        var visibleOnceReadable = await coordinator.VersionStore.GetVisibleVersionAsync(0, location, probe.Snapshot);
        var pendingBeforeThePass = coordinator.VersionStore.PendingAbortedPurges;
        long undone = coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert: the caller's transaction ended, but its undo was deferred rather than skipped,
        // so the version stayed hidden until the pass removed it.
        writer.State.ShouldBe(TransactionState.RolledBack);
        writerVisible.ShouldBeFalse();
        visibleOnceReadable.ShouldBeNull();
        pendingBeforeThePass.ShouldBe([writer.Sequence.Value]);
        unreadable.ShouldBeOfType<StorageCorruptionException>().PageId.ShouldBe(pageId);
        undone.ShouldBe(1);
        RecordCount(storage).ShouldBe(0);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        await coordinator.CommitAsync(probe);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: recovery classifies a writer without an abort record as aborted")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_WriterWithoutAbortRecord_ShouldBeClassifiedAbortedAndScrubbed(bool undoDeferred)
    {
        // Arrange: a rollback whose abort record never reached the journal — rejected after a
        // completed undo, or never attempted because the undo failed and a checkpoint truncated
        // the writer's begin record.
        using var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var abortRecords = new AbortRecordProbe(coordinator) { FailRollbackRecords = true };
        var writer = await BeginWriterAsync(coordinator, storage, undoDeferred ? new FailingIndex(failures: int.MaxValue) : null);
        await coordinator.RollbackAsync(writer);
        writer.State.ShouldBe(TransactionState.RolledBack);
        RecordCount(storage).ShouldBe(undoDeferred ? 1 : 0);
        if (undoDeferred)
        {
            coordinator.Checkpoint();
        }

        // Act: crash, reopen, and analyze the surviving journal.
        var images = storage.CaptureImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();

        // Assert: the completed undo's abort record was rejected (a deferred undo never asks
        // for one); no commit record, so the writer is aborted and nothing it wrote survives.
        abortRecords.RejectedRollbacks.ShouldBe(undoDeferred ? [] : [(long)writer.Sequence.Value]);
        abortRecords.AppendedRollbacks.ShouldBeEmpty();
        plan.Committed.ShouldNotContain(writer.Sequence);
        plan.Aborted.ShouldContain(writer.Sequence);
        RecordCount(reopened).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator lock manager: releasing a deferred writer's locks waits for its undo")]
    public async Task LockManager_ReleaseAllForWriterWithDeferredUndo_ShouldKeepItsLocksUntilTheUndoCompletes()
    {
        // Arrange: a rolled-back writer whose undo failed still holds the row lock.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: 1));
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        await coordinator.RollbackAsync(writer);
        writer.State.ShouldBe(TransactionState.RolledBack);

        // Act: an operation of the rolled-back transaction cleans up a grant it received after
        // the end, as the engines' writer-lock helpers do.
        await coordinator.LockManager.AcquireAsync(writer.Sequence, _row, LockMode.Exclusive);
        coordinator.LockManager.ReleaseAll(writer.Sequence);

        // Assert: the writer still holds the row, so the next writer cannot build on its
        // versions before the undo removes them.
        coordinator.LockManager.TryAcquire(next.Sequence, _row, LockMode.Exclusive).ShouldBeFalse();
        RecordCount(storage).ShouldBe(1);

        // Act: the purge pass completes the undo, and the manager releases the writer.
        coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        await waiting.WaitAsync(_timeout);
        RecordCount(storage).ShouldBe(0);

        // A transaction the manager no longer tracks releases through the same lock manager.
        var other = LockResource.Entry(7, 8);
        coordinator.LockManager.TryAcquire(writer.Sequence, other, LockMode.Exclusive).ShouldBeTrue();
        coordinator.LockManager.TryAcquire(next.Sequence, other, LockMode.Exclusive).ShouldBeFalse();
        coordinator.LockManager.ReleaseAll(writer.Sequence);
        coordinator.LockManager.TryAcquire(next.Sequence, other, LockMode.Exclusive).ShouldBeTrue();

        // An active transaction keeps its locks until it ends.
        var probe = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        coordinator.LockManager.ReleaseAll(next.Sequence);
        coordinator.LockManager.TryAcquire(probe.Sequence, _row, LockMode.Exclusive).ShouldBeFalse();
        await coordinator.CommitAsync(next);
        coordinator.LockManager.TryAcquire(probe.Sequence, _row, LockMode.Exclusive).ShouldBeTrue();
        await coordinator.CommitAsync(probe);
    }

    /// <summary>
    /// The undo runs on a storage that another transaction's failed drain took offline (#1252,
    /// #1243's rule), so its storage bracket cannot begin: the rollback still ends the transaction
    /// with its undo deferred, nothing more is written, a retry is refused, and the reopen's
    /// recovery scrubs the writer, whose journal names it without a commit record. Until #1252
    /// every append was a write of its own, a failed one was recoverable, and the retried undo
    /// completed in place.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: an undo on a storage a failed drain took offline is deferred, and the reopen scrubs the writer")]
    public async Task RollbackAsync_StorageWentOfflineBeforeTheUndo_ShouldDeferTheUndoAndLeaveTheWriterToRecovery()
    {
        // Arrange: a writer the journal file names, and another transaction whose commit's drain
        // fails, which takes the storage offline.
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        storage.Log.Flush();
        var other = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, other);
        storage.JournalStream.FailWrites = 1;
        await Should.ThrowAsync<TransactionCommitUnconfirmedException>(async () => await coordinator.CommitAsync(other));

        // Act
        await coordinator.RollbackAsync(writer);
        var atTheFailure = storage.CaptureClosedImages();

        // Assert: the transaction ended, its version and its lock wait for an undo the offline
        // storage refuses, and nothing more reaches the files. The other transaction ended
        // committed in memory, its outcome left to recovery.
        storage.JournalStream.FailWrites.ShouldBe(0);
        writer.State.ShouldBe(TransactionState.RolledBack);
        coordinator.IsStorageOffline.ShouldBeTrue();
        coordinator.VersionStore.PendingAbortedPurges.ShouldBe([writer.Sequence.Value]);
        RecordCount(storage).ShouldBe(2);
        coordinator.LockManager.TryAcquire(next.Sequence, _row, LockMode.Exclusive).ShouldBeFalse();
        Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint());
        Should.Throw<StorageOfflineException>(() => coordinator.RunVersionPurgePass(CancellationToken.None));
        RecordCount(storage).ShouldBe(2);

        // Act: close, as an engine does, and reopen.
        await coordinator.DisposeAsync();
        storage.Dispose();
        var images = storage.CaptureClosedImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();

        // Assert: the close wrote nothing; recovery classified the writer aborted and scrubbed it,
        // and the other transaction's commit never reached the file.
        images.Journal.ShouldBe(atTheFailure.Journal);
        images.Data.ShouldBe(atTheFailure.Data);
        plan.Aborted.ShouldContain(writer.Sequence);
        plan.Committed.ShouldNotContain(other.Sequence);
        RecordCount(reopened).ShouldBe(0);
    }

    /// <summary>
    /// The undo completes, and its journal records are lost: since #1252 the undo's storage
    /// brackets commit without a drain, so their records wait in the append buffer, and the drain
    /// that carries them (a checkpoint's here) fails, which takes the storage offline (#1243's
    /// rule). The rollback has already released the writer, and the reopen's recovery, which reads
    /// no record of the undo, scrubs the writer from the records the journal file does hold.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: an undo whose records are lost at the next drain takes the storage offline, and the reopen scrubs the writer")]
    public async Task RollbackAsync_UndoRecordsLostAtTheNextDrain_ShouldGoOfflineAndLeaveTheWriterToRecovery()
    {
        // Arrange: a writer the journal file names, and a transaction waiting for its row.
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var journal = storage.Log;
        var writer = await BeginWriterAsync(coordinator, storage);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        storage.Log.Flush();
        long written = journal.WrittenLsn;

        // Act: the rollback undoes the writer in memory and buffers the undo's records; the
        // checkpoint's drain carries them and fails.
        await coordinator.RollbackAsync(writer);
        bool undoBuffered = journal.LastLsn > written && journal.WrittenLsn == written;
        storage.JournalStream.FailWrites = 1;
        var offline = Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint());
        var atTheFailure = storage.CaptureClosedImages();

        // Assert: the rollback released the writer, and the failed drain took the storage offline.
        undoBuffered.ShouldBeTrue();
        storage.JournalStream.FailWrites.ShouldBe(0);
        offline.InnerException.ShouldBeOfType<IOException>();
        writer.State.ShouldBe(TransactionState.RolledBack);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        RecordCount(storage).ShouldBe(0);
        await waiting.WaitAsync(_timeout);
        coordinator.IsStorageOffline.ShouldBeTrue();

        // Act: close, as an engine does, and reopen.
        await coordinator.DisposeAsync();
        storage.Dispose();
        var images = storage.CaptureClosedImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();

        // Assert: the close wrote nothing, and recovery, reading the writer's records without a
        // commit, abort or undo record, classified it aborted and scrubbed it.
        images.Journal.ShouldBe(atTheFailure.Journal);
        images.Data.ShouldBe(atTheFailure.Data);
        plan.Aborted.ShouldContain(writer.Sequence);
        RecordCount(reopened).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator dispose: a writer whose undo still fails survives a clean close for recovery to scrub")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_UndoStillFailsAndStorageClosesCleanly_ShouldLeaveTheWriterForRecoveryToScrub(bool checkpointFirst)
    {
        // Arrange: a rolled-back writer whose undo fails at the rollback and at every retry.
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: int.MaxValue));
        await coordinator.RollbackAsync(writer);
        writer.State.ShouldBe(TransactionState.RolledBack);
        if (checkpointFirst)
        {
            // The checkpoint truncates the writer's begin record and carries it in its active list.
            Checkpoint(coordinator).ShouldContain((long)writer.Sequence.Value);
        }

        // Act: the coordinator reports the undo it could not complete, and the owner closes the
        // storage cleanly anyway, as every engine does.
        await Should.ThrowAsync<IOException>(async () => await coordinator.DisposeAsync());
        storage.Dispose();
        var images = storage.CaptureClosedImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();

        // Assert: the close did not erase the writer's classification, so recovery scrubbed it.
        plan.Committed.ShouldNotContain(writer.Sequence);
        plan.Aborted.ShouldContain(writer.Sequence);
        RecordCount(reopened).ShouldBe(0);
    }

    /// <summary>
    /// The #1225 end gate and the #1226 deferred undo meet. A rollback that starts while a statement
    /// of the writer applies waits for it (#1225), so its undo covers that statement's bracket too;
    /// when the undo then fails, the writer stays tracked and keeps its lock (#1226), but its end
    /// claim still refuses its next statement, so no bracket lands between the failed undo and the
    /// purge pass's retry, which removes everything.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a deferred undo covers the statement the rollback waited for and keeps refusing the writer's statements")]
    public async Task RollbackAsync_UnderARunningStatementWithFailingUndo_ShouldWaitDeferAndRefuseLaterStatements()
    {
        // Arrange: a writer whose index undo fails once, and a second insert of it held inside the apply gate.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: 1));
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var running = Task.Factory.StartNew(() => coordinator.ApplyStatementAsync(writer, bracket =>
        {
            entered.Set();
            release.Wait(_timeout).ShouldBeTrue();
            byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
            RecordVersionStamp.WriteWriter(record, writer.Sequence);
            var (pageId, slotIndex) = storage.Insert(bracket, record);
            coordinator.VersionStore.RecordCreated(writer.Sequence, pageId, slotIndex);
            return 0;
        }).AsTask().GetAwaiter().GetResult(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        entered.Wait(_timeout).ShouldBeTrue();

        // Act
        var rollingBack = coordinator.RollbackAsync(writer).AsTask();
        bool waitedForStatement = !rollingBack.IsCompleted;
        release.Set();
        await running.WaitAsync(_timeout);
        await rollingBack.WaitAsync(_timeout);
        int recordsWhileDeferred = RecordCount(storage);
        var pendingWhileDeferred = coordinator.VersionStore.PendingAbortedPurges;
        var refused = await Should.ThrowAsync<TransactionAbortedException>(async () => await InsertAsync(coordinator, storage, writer));
        bool rowReleasedWhileDeferred = waiting.IsCompleted;
        coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        waitedForStatement.ShouldBeTrue();
        writer.State.ShouldBe(TransactionState.RolledBack);
        recordsWhileDeferred.ShouldBe(2);
        pendingWhileDeferred.ShouldBe([writer.Sequence.Value]);
        refused.Message.ShouldContain("was not applied", Case.Sensitive);
        rowReleasedWhileDeferred.ShouldBeFalse();
        RecordCount(storage).ShouldBe(0);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        await waiting.WaitAsync(_timeout);
        await coordinator.CommitAsync(next);
    }

    /// <summary>
    /// The step after the bracket's commit belongs to the apply: an end on another thread waits for it
    /// and undoes the statement afterwards. A step that throws leaves the statement to that undo.
    /// </summary>
    /// <param name="throws">Whether the step throws.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a rollback waits for the step after the bracket's commit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackAsync_InTheStepAfterTheCommit_ShouldUndoAfterTheStep(bool throws)
    {
        // Arrange
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var fault = new InvalidOperationException("Injected failure of the step.");
        Task? rollingBack = null;
        int recordsInStep = 0;
        bool waited = false;

        // Act
        var error = await Record.ExceptionAsync(async () => await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
            RecordVersionStamp.WriteWriter(record, writer.Sequence);
            var (pageId, slotIndex) = storage.Insert(bracket, record);
            coordinator.VersionStore.RecordCreated(writer.Sequence, pageId, slotIndex);
            return ValueTask.FromResult(7);
        }, committed: result =>
        {
            result.ShouldBe(7);
            using (ExecutionContext.SuppressFlow()) { rollingBack = Task.Run(() => coordinator.RollbackAsync(writer).AsTask()); }
            waited = !rollingBack.Wait(TimeSpan.FromMilliseconds(250));
            recordsInStep = RecordCount(storage);
            if (throws) { throw fault; }
        }));
        await rollingBack.ShouldNotBeNull().WaitAsync(_timeout);

        // Assert
        error.ShouldBe(throws ? fault : null);
        waited.ShouldBeTrue();
        recordsInStep.ShouldBe(1);
        writer.State.ShouldBe(TransactionState.RolledBack);
        RecordCount(storage).ShouldBe(0);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
    }

    /// <summary>
    /// The coordinator's lock-manager view (#1226) and the end's failing of queued requests (#1225)
    /// compose: when a rollback defers its undo, the writer's request still queued behind another
    /// transaction fails at once and is never granted, while the writer keeps the lock it holds,
    /// whatever an engine's clean-up asks of the view, until the purge pass completes the undo.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a deferred undo fails the writer's queued lock request at once and keeps its grants")]
    public async Task RollbackAsync_UndoDeferredWhileWriterWaitsForALock_ShouldFailTheWaitAndKeepTheWritersLocks()
    {
        // Arrange: the writer holds Row and waits for another row a running transaction holds.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var otherRow = LockResource.Entry(7, 9);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: 1));
        var blocker = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.LockManager.AcquireAsync(blocker.Sequence, otherRow, LockMode.Exclusive);
        var parked = coordinator.LockManager.AcquireAsync(writer.Sequence, otherRow, LockMode.Exclusive).AsTask();
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        bool parkedBeforeTheEnd = !parked.IsCompleted;

        // Act: the rollback ends the writer with its undo deferred; an engine then cleans up after
        // the writer through the view, which leaves the release to the manager.
        await coordinator.RollbackAsync(writer);
        var abandoned = await Should.ThrowAsync<TransactionAbortedException>(async () => await parked.WaitAsync(_timeout));
        coordinator.LockManager.ReleaseAll(writer.Sequence);
        bool rowReleasedBeforeTheUndo = waiting.IsCompleted;
        await coordinator.CommitAsync(blocker);
        bool otherRowFreeAfterTheBlocker = coordinator.LockManager.TryAcquire(next.Sequence, otherRow, LockMode.Exclusive);
        coordinator.RunVersionPurgePass(CancellationToken.None);

        // Assert
        parkedBeforeTheEnd.ShouldBeTrue();
        writer.State.ShouldBe(TransactionState.RolledBack);
        abandoned.Message.ShouldStartWith($"Transaction {writer.Sequence} ended while it waited", Case.Sensitive);
        rowReleasedBeforeTheUndo.ShouldBeFalse();
        otherRowFreeAfterTheBlocker.ShouldBeTrue();
        await waiting.WaitAsync(_timeout);
        RecordCount(storage).ShouldBe(0);
        await coordinator.CommitAsync(next);
    }

    /// <summary>
    /// The drain is the first await of a started rollback (#1225), and like the undo and the abort
    /// record it observes no token: a token canceled while the rollback waits for the writer's
    /// running statement does not stop the rollback (#1226).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator rollback: a token canceled while the rollback waits for a running statement does not stop it")]
    public async Task RollbackAsync_TokenCanceledWhileDrainingARunningStatement_ShouldRunToCompletion()
    {
        // Arrange: a statement of the writer held inside the apply gate, and a transaction waiting for the writer's row.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var running = StartHeldInsert(coordinator, storage, writer, entered, release);
        entered.Wait(_timeout).ShouldBeTrue();
        using var canceled = new CancellationTokenSource();

        // Act: the rollback starts, waits for the statement, and its token is canceled meanwhile.
        var rollingBack = coordinator.RollbackAsync(writer, canceled.Token).AsTask();
        canceled.Cancel();
        bool waitedForStatement = !rollingBack.IsCompleted;
        release.Set();
        await running.WaitAsync(_timeout);
        await rollingBack.WaitAsync(_timeout);

        // Assert: the rollback ran to completion and undid both statements.
        waitedForStatement.ShouldBeTrue();
        writer.State.ShouldBe(TransactionState.RolledBack);
        await waiting.WaitAsync(_timeout);
        RecordCount(storage).ShouldBe(0);
        await coordinator.CommitAsync(next);
    }

    /// <summary>
    /// A checkpoint truncates the journal before it appends its own record, which lists the
    /// transactions whose begin records the truncation destroyed. When that append fails, the
    /// journal no longer names a rolled-back writer whose undo is deferred, while its version sits
    /// in the flushed data pages. The storage's checkpoint anchor, written into the file header
    /// before the truncation, still names it, so recovery scrubs it after a crash and after a clean
    /// close alike (#1226 integration review).
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator checkpoint: a lost checkpoint record does not resurrect a writer whose undo is deferred")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_RecordLostWhileUndoIsDeferred_ShouldStillScrubTheWriterAtTheNextOpen(bool cleanClose)
    {
        // Arrange: a rolled-back writer whose undo keeps failing.
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: int.MaxValue));
        var location = storage.PackLocation(storage.LastInserted.PageId, storage.LastInserted.SlotIndex);
        await coordinator.RollbackAsync(writer);
        writer.State.ShouldBe(TransactionState.RolledBack);

        // Act: tear the first frame of the new cycle, leaving no verifiable journal.
        // The journal holds every record first, so the checkpoint's first journal write is its own
        // record (#1252: appends are buffered); the failed write takes the storage offline.
        storage.Log.Flush();
        storage.JournalStream.TearWrites = 1;
        var offline = Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint());
        offline.InnerException.ShouldBeOfType<IOException>();
        storage.JournalStream.TearWrites.ShouldBe(0);
        bool journalNamesTheWriter = storage.Log.ReadAll().Any(record => record.TransactionSequence == (long)writer.Sequence.Value);
        (byte[] Data, byte[] Journal) images;
        if (cleanClose)
        {
            // The storage is offline: the coordinator cannot run the undo, and the close writes nothing.
            await coordinator.DisposeAsync();
            storage.Dispose();
            images = storage.CaptureClosedImages();
        }
        else
        {
            images = storage.CaptureClosedImages();
        }

        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        var anchored = reopened.CheckpointActiveTransactions;
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();
        var reader = await recovered.BeginAsync(IsolationLevel.Snapshot);

        // Assert: the journal lost the writer, the anchor did not, and nothing of it survives;
        // the open's own checkpoint then replaced the anchor.
        journalNamesTheWriter.ShouldBeFalse();
        anchored.ShouldBe([(long)writer.Sequence.Value]);
        reopened.CheckpointActiveTransactions.ShouldBeEmpty();
        plan.Committed.ShouldNotContain(writer.Sequence);
        plan.Aborted.ShouldContain(writer.Sequence);
        RecordCount(reopened).ShouldBe(0);
        (await recovered.VersionStore.GetVisibleVersionAsync(0, location, reader.Snapshot)).ShouldBeNull();
        await recovered.CommitAsync(reader);
        if (!cleanClose)
        {
            await coordinator.DisposeAsync();
            storage.Dispose();
        }
    }

    /// <summary>
    /// The anchor used to hold 980 sequences, readers included, and above that the checkpoint was
    /// refused as busy while the journal kept growing (#1242). Now it lists writers only and a
    /// header slot chains anchor pages for what it cannot hold: 1,000 writers in flight are all
    /// classified after a checkpoint whose own record was lost, and all of their versions scrubbed.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator checkpoint: more writers than a header slot holds are anchored on a chain and scrubbed after a lost checkpoint record")]
    public async Task Checkpoint_ThousandWritersAndLostRecord_ShouldClassifyEveryWriterThroughTheChainedAnchor()
    {
        // Arrange
        const int writers = 1_000;
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var contexts = new TransactionContext[writers];
        for (int i = 0; i < writers; i++)
        {
            contexts[i] = await coordinator.BeginAsync(IsolationLevel.Snapshot);
            await InsertAsync(coordinator, storage, contexts[i]);
        }

        // Act: allow the new anchor's initialization image to drain, then fail the
        // checkpoint record after its first sector; the process stops with only the header anchor.
        storage.Log.Flush();
        storage.JournalStream.SkipWrites = 2;
        storage.JournalStream.TearWrites = 1;
        Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint()).InnerException.ShouldBeOfType<IOException>();
        var images = storage.CaptureClosedImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var anchored = reopened.CheckpointActiveTransactions;
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();

        // Assert
        reopened.Log.ReadAll().ShouldAllBe(record => record.Type == JournalRecordType.Checkpoint);
        storage.JournalStream.SkipWrites.ShouldBe(0);
        storage.JournalStream.TearWrites.ShouldBe(0);
        using var lost = StorageJournal.Create(new MemoryStream(images.Journal));
        lost.ReadAll().ShouldBeEmpty();
        anchored.Count.ShouldBe(writers);
        anchored.ShouldBe(contexts.Select(context => (long)context.Sequence.Value).Order(), ignoreOrder: false);
        contexts.ShouldAllBe(context => plan.Aborted.Contains(context.Sequence));
        RecordCount(reopened).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator checkpoint: a lost checkpoint record does not commit a writer still in flight at a crash")]
    public async Task Checkpoint_RecordLostWhileAWriterIsActive_ShouldClassifyTheWriterAbortedAfterACrash()
    {
        // Arrange
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator, storage);
        var location = storage.PackLocation(storage.LastInserted.PageId, storage.LastInserted.SlotIndex);

        // Act: the checkpoint loses its record, then the process stops.
        storage.Log.Flush();
        storage.JournalStream.TearWrites = 1;
        Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint()).InnerException.ShouldBeOfType<IOException>();
        storage.CheckpointActiveTransactions.ShouldBe([(long)writer.Sequence.Value]);
        var images = storage.CaptureClosedImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();
        var reader = await recovered.BeginAsync(IsolationLevel.Snapshot);

        // Assert: the crash left no verifiable frames, the anchor survived, and the uncommitted
        // version is scrubbed.
        using var lost = StorageJournal.Create(new MemoryStream(images.Journal));
        lost.ReadAll().ShouldBeEmpty();
        plan.Aborted.ShouldContain(writer.Sequence);
        RecordCount(reopened).ShouldBe(0);
        (await recovered.VersionStore.GetVisibleVersionAsync(0, location, reader.Snapshot)).ShouldBeNull();
        await recovered.CommitAsync(reader);
        await coordinator.DisposeAsync();
        storage.Dispose();
    }

    /// <summary>
    /// A commit record that reached the journal cannot be taken back, so a commit whose durable
    /// flush fails after the append is reported as committed but unconfirmed, never as aborted:
    /// the writer is not undone in memory (its undo could not even succeed here). The failed
    /// flush takes the storage offline (#1243): every later begin, statement and checkpoint is
    /// refused, nothing more reaches the journal or the data file, and the close is quiet even
    /// with a writer whose undo cannot run. The reopen's recovery decides the outcome: committed
    /// when the record's bytes survived, nothing at all when they were lost with the flush.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator commit: a commit record that cannot be made durable takes the storage offline, and recovery decides")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitAsync_CommitRecordFlushFails_ShouldGoOfflineAndLeaveTheOutcomeToRecovery(bool recordSurvives)
    {
        // Arrange: a durable commit, then a writer whose undo would fail, another writer, and a
        // transaction waiting for the first writer's row.
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var durable = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, durable);
        await coordinator.CommitAsync(durable);
        long confirmedJournal = storage.JournalStream.FlushedLength;
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: int.MaxValue));
        var other = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, other);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();

        // Act: the commit record is appended, and its durable flush fails.
        storage.JournalStream.FailFlushes = 1;
        var error = await Should.ThrowAsync<TransactionCommitUnconfirmedException>(async () => await coordinator.CommitAsync(writer));
        var atTheFailure = storage.CaptureClosedImages();
        var refusals = new Exception[]
        {
            await Should.ThrowAsync<StorageOfflineException>(async () => await coordinator.BeginAsync(IsolationLevel.Snapshot)),
            await Should.ThrowAsync<StorageOfflineException>(async () => await InsertAsync(coordinator, storage, next)),
            Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint()),
        };
        await waiting.WaitAsync(_timeout);
        await coordinator.DisposeAsync();
        storage.Dispose();
        var images = storage.CaptureClosedImages();
        var journal = recordSurvives ? images.Journal : images.Journal[..(int)confirmedJournal];
        using var reopened = RollbackStorage.Open(images.Data, journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();

        // Assert: committed in memory and released, not undone; nothing written after the
        // failure, the close included.
        var offline = error.InnerException.ShouldBeOfType<StorageOfflineException>();
        offline.InnerException.ShouldBeOfType<IOException>();
        error.Message.ShouldContain("outcome is unknown");
        writer.State.ShouldBe(TransactionState.Committed);
        coordinator.IsStorageOffline.ShouldBeTrue();
        refusals.ShouldAllBe(refusal => refusal.InnerException == offline.InnerException);
        images.Journal.ShouldBe(atTheFailure.Journal);
        images.Data.ShouldBe(atTheFailure.Data);

        // Assert: recovery decided, and kept the durable commit either way. With the record lost,
        // the journal ends before both writers, so it names neither and their rows were never
        // written to the data file.
        if (recordSurvives)
        {
            plan.Aborted.ShouldContain(other.Sequence);
            plan.Aborted.ShouldNotContain(writer.Sequence);
        }

        RecordCount(reopened).ShouldBe(recordSurvives ? 2 : 1);
        reopened.IsOffline.ShouldBeFalse();
    }

    /// <summary>
    /// A commit the coordinator acknowledged survives a process crash in every durability mode,
    /// <see cref="StorageCommitDurability.None"/> included (#1252): the logical commit drains the
    /// journal's append buffer through its record before <c>CommitAsync</c> returns
    /// (<c>Storage.EnsureCommitDurable</c>), so the files as the operating system holds them at
    /// that moment, with nothing of the process, carry the commit record and every record of the
    /// statement brackets ahead of it.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator commit: an acknowledged commit survives a process crash in every durability mode")]
    [InlineData(StorageCommitDurability.None)]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    public async Task CommitAsync_ProcessCrashAfterAcknowledgment_ShouldKeepTheCommit(StorageCommitDurability durability)
    {
        // Arrange: a writer whose statement bracket committed without awaiting durability, so its
        // records wait in the append buffer for the transaction's commit.
        using var storage = RollbackStorage.Create(durability);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, writer);
        var location = storage.PackLocation(storage.LastInserted.PageId, storage.LastInserted.SlotIndex);
        var beforeTheCommit = storage.CaptureClosedImages();

        // Act: the commit is acknowledged, and the process stops at once: the files keep what the
        // operating system was handed, without a flush or a close.
        await coordinator.CommitAsync(writer);
        var images = storage.CaptureClosedImages();
        using var reopened = RollbackStorage.Open(images.Data, images.Journal);
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        recovered.CompleteRecovery();
        var reader = await recovered.BeginAsync(IsolationLevel.Snapshot);

        // Assert: the statement's records were still buffered before the commit; after it the
        // reopen's recovery reads the writer as committed, and a new snapshot sees its version.
        StorageJournal.Create(new MemoryStream(beforeTheCommit.Journal)).ReadAll()
            .ShouldNotContain(record => record.TransactionSequence == (long)writer.Sequence.Value);
        plan.Committed.ShouldContain(writer.Sequence);
        plan.Aborted.ShouldNotContain(writer.Sequence);
        RecordCount(reopened).ShouldBe(1);
        (await recovered.VersionStore.GetVisibleVersionAsync(0, location, reader.Snapshot)).ShouldNotBeNull();
        await recovered.CommitAsync(reader);
    }

    /// <summary>
    /// A storage that went offline releases no lock until the reopen: a writer holding one keeps
    /// it, since its undo cannot run. Wired the way the engines wire it, the storage's offline hook
    /// ends every lock wait with the offline error as the cause, and every later wait fails at
    /// once, while a request the table can grant is still granted (#1268 review). Before, a
    /// request queued behind the holder waited until the reopen. Both journal failures a commit
    /// can meet take that path: the durable flush (#1243), and the drain of the append buffer
    /// that runs ahead of it (#1252), which reports the same
    /// <see cref="StorageOfflineCause.JournalFlush"/> and names the write in its message. It does the same to a
    /// request that still looks for its grant and does not sleep yet.
    /// </summary>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator offline: the offline hook ends every lock wait, and later waits fail at once")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AbandonLockWaits_StorageGoesOffline_ShouldEndEveryWaitWithTheOfflineError(bool drainFails, bool looks)
    {
        // Arrange: a holder of the row, a request queued behind it, and a transaction that will
        // ask later.
        var storage = RollbackStorage.Create();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        storage.OnOffline = coordinator.AbandonLockWaits;
        var holder = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.LockManager.AcquireAsync(holder.Sequence, _row, LockMode.Exclusive);
        var queued = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var late = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var locks = coordinator.LockManager;
        locks.LookTime = looks ? TimeSpan.FromHours(1) : TimeSpan.Zero;
        locks.MaxLooking = 1;
        var request = Task.Factory.StartNew(() => locks.AcquireAsync(queued.Sequence, _row, LockMode.Exclusive).AsTask(), TaskCreationOptions.LongRunning);
        SpinWait.SpinUntil(() => looks ? locks.LookingCount == 1 : request.IsCompleted, _timeout).ShouldBeTrue();
        var waiting = request.Unwrap();
        bool queuedWhileOnline = !waiting.IsCompleted;

        // Act: a commit's drain of the append buffer, or its durable flush after the drain, fails,
        // which takes the storage offline.
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, writer);
        if (drainFails)
        {
            storage.JournalStream.FailWrites = 1;
        }
        else
        {
            storage.JournalStream.FailFlushes = 1;
        }

        await Should.ThrowAsync<TransactionCommitUnconfirmedException>(async () => await coordinator.CommitAsync(writer));
        var offline = storage.OfflineError.ShouldNotBeNull();
        var queuedFailure = await Should.ThrowAsync<TransactionAbortedException>(() => waiting.WaitAsync(_timeout));
        var lateWait = coordinator.LockManager.AcquireAsync(late.Sequence, _row, LockMode.Exclusive);
        bool lateFailedAtOnce = lateWait.IsCompleted;
        var lateFailure = await Should.ThrowAsync<TransactionAbortedException>(async () => await lateWait);
        var granted = coordinator.LockManager.AcquireAsync(late.Sequence, LockResource.Entry(8, 8), LockMode.Exclusive);
        bool grantedAtOnce = granted.IsCompletedSuccessfully;
        bool holderStillHolds = !coordinator.LockManager.TryAcquire(late.Sequence, _row, LockMode.Shared);
        await coordinator.DisposeAsync();
        storage.Dispose();

        // Assert
        queuedWhileOnline.ShouldBeTrue();
        offline.Cause.ShouldBe(StorageOfflineCause.JournalFlush);
        offline.Message.ShouldContain(drainFails ? "a write of the journal" : "a durable flush of the journal");
        storage.JournalStream.FailWrites.ShouldBe(0);
        storage.JournalStream.FailFlushes.ShouldBe(0);
        queuedFailure.InnerException.ShouldBeSameAs(offline);
        lateFailedAtOnce.ShouldBeTrue();
        lateFailure.InnerException.ShouldBeSameAs(offline);
        StorageOfflineException.Find(lateFailure).ShouldBeSameAs(offline);
        grantedAtOnce.ShouldBeTrue();
        holderStillHolds.ShouldBeTrue();
    }

    /// <summary>
    /// A transient undo failure is retried on its own backoff (#1226 owner decision of
    /// 2026-10-04): the first retry is due 100 ms after the deferral, not a maintenance interval
    /// later, and the retry that succeeds releases the writer's locks to the transaction waiting
    /// for them.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator deferred undo: the first retry is due 100 ms after the deferral")]
    public async Task RetryDeferredUndo_TransientUndoFailure_ShouldReleaseTheWriterAtTheFirstRetry()
    {
        // Arrange
        var time = new ManualTime();
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records, time)
        {
            DeferredUndoRetryLimit = TimeSpan.FromHours(1),
        };
        int signals = 0;
        coordinator.OnUndoDeferred = () => Interlocked.Increment(ref signals);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: 1));
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var waiting = coordinator.LockManager.AcquireAsync(next.Sequence, _row, LockMode.Exclusive).AsTask();

        // Act
        await coordinator.RollbackAsync(writer);
        var dueAtTheDeferral = coordinator.NextDeferredUndoRetry;
        time.Advance(TimeSpan.FromMilliseconds(60));
        long early = coordinator.RetryDeferredUndo(CancellationToken.None);
        bool waitingAfterTheEarlyCall = !waiting.IsCompleted;
        time.Advance(TimeSpan.FromMilliseconds(40));
        long undone = coordinator.RetryDeferredUndo(CancellationToken.None);
        await waiting.WaitAsync(_timeout);

        // Assert
        signals.ShouldBe(1);
        dueAtTheDeferral.ShouldBe(TimeSpan.FromMilliseconds(100));
        early.ShouldBe(0);
        waitingAfterTheEarlyCall.ShouldBeTrue();
        undone.ShouldBeGreaterThan(0);
        coordinator.NextDeferredUndoRetry.ShouldBeNull();
        coordinator.VersionStore.PendingAbortedPurges.ShouldBeEmpty();
        await coordinator.CommitAsync(next);
    }

    /// <summary>
    /// An undo that keeps failing is retried at 100, 200, 400 ms and so on, doubling up to the
    /// configured limit, and every failed retry reports the failure.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator deferred undo: failed retries double the delay up to the limit")]
    public async Task RetryDeferredUndo_UndoKeepsFailing_ShouldDoubleTheDelayUpToTheLimit()
    {
        // Arrange
        var time = new ManualTime();
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records, time)
        {
            DeferredUndoRetryLimit = TimeSpan.FromSeconds(1),
        };
        // One failure defers the undo at the rollback, six more fail the retries below.
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: 7));
        await coordinator.RollbackAsync(writer);

        // Act
        var delays = new List<TimeSpan>();
        for (int retry = 0; retry < 6; retry++)
        {
            var due = coordinator.NextDeferredUndoRetry.ShouldNotBeNull();
            delays.Add(due);
            time.Advance(due);
            Should.Throw<IOException>(() => coordinator.RetryDeferredUndo(CancellationToken.None));
        }

        time.Advance(coordinator.NextDeferredUndoRetry!.Value);
        long undone = coordinator.RetryDeferredUndo(CancellationToken.None);

        // Assert
        delays.ShouldBe(
        [
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(800),
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1),
        ]);
        undone.ShouldBeGreaterThan(0);
        coordinator.NextDeferredUndoRetry.ShouldBeNull();
    }

    /// <summary>
    /// A checkpoint waits for the statement apply gate, so a sustained statement load cannot keep
    /// a storage bracket open at every attempt and refuse every checkpoint as busy (#1254).
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator checkpoint: checkpoints succeed under a sustained statement load")]
    public async Task Checkpoint_SustainedStatementLoad_ShouldSucceedEveryTime()
    {
        // Arrange: four sessions writing back to back.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using var stop = new CancellationTokenSource();
        long statements = 0;
        var load = Enumerable.Range(0, 4).Select(_ => DedicatedTestTask.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var context = await coordinator.BeginAsync(IsolationLevel.Snapshot);
                await InsertAsync(coordinator, storage, context);
                await coordinator.CommitAsync(context);
                Interlocked.Increment(ref statements);
            }
        })).ToArray();
        while (Interlocked.Read(ref statements) < 100)
        {
            await Task.Delay(1);
        }

        // Act
        int busy = 0;
        for (int i = 0; i < 25; i++)
        {
            try
            {
                coordinator.Checkpoint();
            }
            catch (StorageTransactionException)
            {
                busy++;
            }

            await Task.Delay(1);
        }

        stop.Cancel();
        await Task.WhenAll(load).WaitAsync(_timeout);

        // Assert
        busy.ShouldBe(0);
        Interlocked.Read(ref statements).ShouldBeGreaterThan(100);
    }

    /// <summary>
    /// A deferred undo that keeps failing must not stop the version-purge pass from reclaiming
    /// committed tombstones below the writer: the pass still prunes, then reports the failure.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator purge pass: an undo that keeps failing does not stop pruning")]
    public async Task RunVersionPurgePass_DeferredUndoKeepsFailing_ShouldStillPruneAndThenReportTheFailure()
    {
        // Arrange: a committed delete leaves a prunable tombstone, then a later writer's rollback
        // defers an undo that keeps failing.
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var creator = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, creator);
        var (pageId, slotIndex) = storage.LastInserted;
        await coordinator.CommitAsync(creator);
        var deleter = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.ApplyStatementAsync(deleter, bracket =>
        {
            var record = storage.Read(pageId, slotIndex).ToArray();
            storage.Update(bracket, pageId, slotIndex, RecordVersionStamp.WithDeleter(record, deleter.Sequence));
            coordinator.VersionStore.RecordTombstoned(deleter.Sequence, pageId, slotIndex);
            return 0;
        });
        await coordinator.CommitAsync(deleter);
        var writer = await BeginWriterAsync(coordinator, storage, new FailingIndex(failures: int.MaxValue));
        await coordinator.RollbackAsync(writer);
        int before = RecordCount(storage);

        // Act
        var error = Should.Throw<IOException>(() => coordinator.RunVersionPurgePass(CancellationToken.None));

        // Assert: the tombstone was reclaimed, the deferred writer's version was not, and the
        // writer still bounds the prune and waits for the next pass.
        before.ShouldBe(2);
        error.Message.ShouldBe("Injected index undo failure.");
        RecordCount(storage).ShouldBe(1);
        RecordVersionStamp.ReadStamps(storage.Read(storage.LastInserted.PageId, storage.LastInserted.SlotIndex).Span).Writer.ShouldBe(writer.Sequence);
        coordinator.VersionStore.PendingAbortedPurges.ShouldBe([writer.Sequence.Value]);
        coordinator.Manager.OldestActive.ShouldBe(writer.Sequence);
        await Should.ThrowAsync<IOException>(async () => await coordinator.DisposeAsync());
    }

    /// <summary>
    /// A statement bracket ends even when its advisory rollback record cannot be appended, and the
    /// statement's own failure is the error its caller sees: the engines name it as the cause of an
    /// aborted transaction, so a journal error must not replace it. Since #1252 an append writes
    /// nothing, so the rollback record's append fails only when the journal is offline or a drain
    /// of a full buffer fails: here a drain made while the statement runs fails, which takes the
    /// storage offline (#1243's rule), and the bracket's rollback record is refused.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator apply: a failed statement keeps its own error when the bracket's rollback record is lost")]
    public async Task ApplyStatementAsync_StatementFailsAndRollbackRecordIsLost_ShouldSurfaceTheStatementsError()
    {
        // Arrange
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        long lastBeforeTheRollback = 0;

        // Act: the statement writes a record, a drain of the records it buffered fails, and the
        // statement fails.
        Func<StorageTransaction, int> failingStatement = bracket =>
        {
            byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
            RecordVersionStamp.WriteWriter(record, writer.Sequence);
            storage.Insert(bracket, record);
            storage.JournalStream.FailWrites = 1;
            Should.Throw<StorageOfflineException>(() => storage.Log.Flush());
            lastBeforeTheRollback = storage.Log.LastLsn;
            throw new InvalidOperationException("The statement's own failure.");
        };
        var error = await Should.ThrowAsync<InvalidOperationException>(async () => await coordinator.ApplyStatementAsync(writer, failingStatement));

        // Assert: the bracket's rollback record was refused (no LSN was assigned after the failed
        // drain), the bracket still ended, and the statement wrote nothing; the failed drain took
        // the storage offline.
        error.Message.ShouldBe("The statement's own failure.");
        storage.JournalStream.FailWrites.ShouldBe(0);
        storage.Log.LastLsn.ShouldBe(lastBeforeTheRollback);
        coordinator.PairedTransactionCount.ShouldBe(0);
        RecordCount(storage).ShouldBe(0);
        coordinator.IsStorageOffline.ShouldBeTrue();
        Should.Throw<StorageOfflineException>(() => coordinator.Checkpoint());
    }

    /// <summary>
    /// What a caller gives up when its statement was not applied is given up before another statement
    /// can begin, whichever step failed. A step that fails after the commit leaves the statement applied.
    /// </summary>
    /// <param name="failing">The step that fails.</param>
    /// <param name="expected">Whether the statement was rolled back.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Coordinator apply: a statement that was not applied reports it before the next one begins")]
    [InlineData("none", false)]
    [InlineData("apply", true)]
    [InlineData("commit", true)]
    [InlineData("committed", false)]
    public async Task ApplyStatementAsync_StatementNotApplied_ShouldReportItUnderTheGate(string failing, bool expected)
    {
        // Arrange
        using var storage = RollbackStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var next = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        Task? waiting = null;
        int calls = 0;
        int recordsSeen = -1;
        bool nextWaited = false;

        // Act
        var error = await Record.ExceptionAsync(async () => await coordinator.ApplyStatementAsync(writer, bracket =>
        {
            byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
            RecordVersionStamp.WriteWriter(record, writer.Sequence);
            var (pageId, slotIndex) = storage.Insert(bracket, record);
            coordinator.VersionStore.RecordCreated(writer.Sequence, pageId, slotIndex);
            using (ExecutionContext.SuppressFlow())
            { waiting = Task.Run(() => coordinator.ApplyStatementAsync(next, _ => 0).AsTask()); }
            if (failing == "apply") { throw new InvalidOperationException(failing); }
            if (failing == "commit") { storage.JournalStream.FailWrites = 1; }
            return ValueTask.FromResult(0);
        }, durable: true, committed: _ =>
        {
            if (failing == "committed") { throw new InvalidOperationException(failing); }
        }, rolledBack: () =>
        {
            calls++;
            recordsSeen = RecordCount(storage);
            nextWaited = !waiting!.Wait(TimeSpan.FromMilliseconds(100));
        }));
        await Record.ExceptionAsync(() => waiting.ShouldNotBeNull().WaitAsync(_timeout));

        // Assert
        (error is null).ShouldBe(failing == "none");
        calls.ShouldBe(expected ? 1 : 0);
        nextWaited.ShouldBe(expected);
        // The failed commit takes the storage offline, and an offline storage restores no page.
        recordsSeen.ShouldBe(failing switch { "apply" => 0, "commit" => 1, _ => -1 });
        coordinator.IsStorageOffline.ShouldBe(failing == "commit");
    }

    private static Task StartHeldInsert(
        TransactionCoordinator coordinator, RollbackStorage storage, TransactionContext writer, ManualResetEventSlim entered, ManualResetEventSlim release)
        => Task.Factory.StartNew(() => coordinator.ApplyStatementAsync(writer, bracket =>
        {
            entered.Set();
            release.Wait(_timeout).ShouldBeTrue();
            byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
            RecordVersionStamp.WriteWriter(record, writer.Sequence);
            var (pageId, slotIndex) = storage.Insert(bracket, record);
            coordinator.VersionStore.RecordCreated(writer.Sequence, pageId, slotIndex);
            return 0;
        }).AsTask().GetAwaiter().GetResult(), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>
    /// Checkpoints through the coordinator and returns the writers the checkpoint listed, as its
    /// hook saw them. The capture starts unset and must be set, so a hook that never fired fails
    /// here instead of passing an empty list to a <c>ShouldNotContain</c>.
    /// </summary>
    private static long[] Checkpoint(TransactionCoordinator coordinator)
    {
        long[]? captured = null;
        coordinator.BeforeCheckpoint = sequences => captured = sequences;
        try
        {
            coordinator.Checkpoint();
        }
        finally
        {
            coordinator.BeforeCheckpoint = null;
        }

        return captured.ShouldNotBeNull();
    }

    /// <summary>
    /// Begins a transaction that inserted one stamped record (and, given an index, tombstoned one
    /// index entry) and holds the row lock.
    /// </summary>
    private static async Task<TransactionContext> BeginWriterAsync(
        TransactionCoordinator coordinator, RollbackStorage storage, RecordVersionIndex? index = null)
    {
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await InsertAsync(coordinator, storage, writer);
        if (index is not null)
        {
            var (pageId, slotIndex) = storage.LastInserted;
            coordinator.VersionStore.RecordIndexEntryTombstoned(writer.Sequence, index, new byte[] { 1 }, storage.PackLocation(pageId, slotIndex));
        }

        await coordinator.LockManager.AcquireAsync(writer.Sequence, _row, LockMode.Exclusive);
        return writer;
    }

    private static ValueTask<int> InsertAsync(TransactionCoordinator coordinator, RollbackStorage storage, TransactionContext context)
        => coordinator.ApplyStatementAsync(context, bracket =>
        {
            byte[] record = new byte[RecordVersionStamp.HeaderSize + 1];
            RecordVersionStamp.WriteWriter(record, context.Sequence);
            record[RecordVersionStamp.HeaderSize] = 42;
            var (pageId, slotIndex) = storage.Insert(bracket, record);
            coordinator.VersionStore.RecordCreated(context.Sequence, pageId, slotIndex);
            return 0;
        });

    /// <summary>
    /// Points a slot entry's offset at the last byte of its page, so the record it describes runs
    /// past the page: the slotted read reports the page malformed. Returns the entry's bytes.
    /// </summary>
    private static byte[] MalformSlotEntry(Storage.Storage storage, PageId pageId, int slotIndex)
    {
        using var handle = storage.PageManager.GetPage(pageId);
        var entry = handle.Page.AsSpan().Slice(Page.Size - ((slotIndex + 1) * 4), 4);
        byte[] original = entry.ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(entry, Page.Size - 1);
        return original;
    }

    private static void RestoreSlotEntry(Storage.Storage storage, PageId pageId, int slotIndex, byte[] original)
    {
        using var handle = storage.PageManager.GetPage(pageId);
        original.CopyTo(handle.Page.AsSpan().Slice(Page.Size - ((slotIndex + 1) * 4), 4));
    }

    private static int RecordCount(Storage.Storage storage)
    {
        using var iterator = storage.GetUnitIterator();
        int count = 0;
        while (iterator.MoveNext())
        {
            count++;
        }

        return count;
    }

    /// <summary>An index whose entry undo blocks until released, observing the token it is given.</summary>
    private sealed class BlockingIndex : RecordVersionIndex
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<CancellationToken> _tokens = new();

        internal Task Entered => _entered.Task;

        internal IReadOnlyList<CancellationToken> Tokens
        {
            get
            {
                lock (_tokens)
                {
                    return [.. _tokens];
                }
            }
        }

        internal void Release() => _released.TrySetResult();

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
            => default;

        protected override async ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            lock (_tokens)
            {
                _tokens.Add(cancellationToken);
            }

            _entered.TrySetResult();
            await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>A clock that moves only when the test advances it.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>An index whose entry undo fails a set number of times.</summary>
    private sealed class FailingIndex : RecordVersionIndex
    {
        private int _failures;

        internal FailingIndex(int failures)
        {
            _failures = failures;
        }

        protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
            => default;

        protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference, TransactionSequence writer, CancellationToken cancellationToken)
        {
            if (_failures > 0)
            {
                _failures--;
                throw new IOException("Injected index undo failure.");
            }

            return default;
        }
    }

    /// <summary>
    /// Watches the abort records the coordinator appends and can reject them, through the
    /// coordinator's abort-record hook. It replaces a decorator of the removed
    /// <c>IStorageJournal</c> contract (#1257); the journal itself is the storage's own.
    /// </summary>
    private sealed class AbortRecordProbe
    {
        private readonly List<long> _appended = new();
        private readonly List<long> _rejected = new();

        internal AbortRecordProbe(TransactionCoordinator coordinator)
        {
            coordinator.BeforeAbortRecord = OnAbortRecord;
        }

        internal bool FailRollbackRecords { get; set; }

        internal IReadOnlyList<long> AppendedRollbacks
        {
            get
            {
                lock (_appended)
                {
                    return [.. _appended];
                }
            }
        }

        internal IReadOnlyList<long> RejectedRollbacks
        {
            get
            {
                lock (_appended)
                {
                    return [.. _rejected];
                }
            }
        }

        // Runs just before the coordinator appends the abort record; a throw rejects it.
        private void OnAbortRecord(long transactionSequence)
        {
            lock (_appended)
            {
                if (FailRollbackRecords)
                {
                    _rejected.Add(transactionSequence);
                    throw new IOException("Injected abort-record failure.");
                }

                _appended.Add(transactionSequence);
            }
        }
    }

    // Only the record-space boundary is a test double. Pages, record iteration, transactions,
    // durability, journal replay, and truncation are real Storage; the checkpoint and
    // abort-record hooks are the coordinator's own (#1257).
    private sealed class RollbackStorage : Storage.Storage
    {
        private readonly MemoryStream _data;
        private readonly FaultingMemoryStream _journal;

        private RollbackStorage(MemoryStream data, FaultingMemoryStream journal, bool reopen, StorageCommitDurability durability = StorageCommitDurability.Synchronous)
            : base(StorageModel.KeyValue, new StorageStream(new SimulatedDurableFileHandle(data)), new StorageStream(new SimulatedDurableFileHandle(journal)), new StorageStream(new MemoryStream()))
        {
            _data = data;
            _journal = journal;

            // Chosen before the storage is initialized: an initialized storage never enters or
            // leaves None (owner decision 26 of 2026-10-06).
            CommitDurability = durability;
            if (reopen)
            {
                OpenExisting(checkpointOnOpen: false);
            }
            else
            {
                InitializeNew((Name)"rollback-test");
            }
        }

        internal StorageJournal Log => WriteAheadLog;

        /// <summary>Gets the journal's backing stream, whose writes a test can fail.</summary>
        internal FaultingMemoryStream JournalStream => _journal;

        internal (PageId PageId, int SlotIndex) LastInserted { get; private set; }

        internal static RollbackStorage Create(StorageCommitDurability durability = StorageCommitDurability.Synchronous)
            => new(new MemoryStream(), new FaultingMemoryStream(), reopen: false, durability);

        internal static RollbackStorage Open(byte[] data, byte[] journal) => new(Copy(data), Copy(journal), reopen: true);

        internal (byte[] Data, byte[] Journal) CaptureImages()
        {
            Flush();
            return (_data.ToArray(), _journal.ToArray());
        }

        /// <summary>Gets the bytes a closed storage left behind (a memory stream keeps them after disposal).</summary>
        internal (byte[] Data, byte[] Journal) CaptureClosedImages() => (_data.ToArray(), _journal.ToArray());

        internal (PageId PageId, int SlotIndex) Insert(StorageTransaction bracket, ReadOnlySpan<byte> data)
            => LastInserted = InsertRecord(bracket, data);

        internal ReadOnlyMemory<byte> Read(PageId pageId, int slotIndex) => ReadRecord(pageId, slotIndex);

        internal void Update(StorageTransaction bracket, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
            => UpdateRecord(bracket, pageId, slotIndex, record);

        internal void Delete(StorageTransaction bracket, PageId pageId, int slotIndex)
            => DeleteRecord(bracket, pageId, slotIndex);

        internal ulong PackLocation(PageId pageId, int slotIndex)
            => ((ulong)(long)pageId << 16) | (ushort)slotIndex;

        internal (PageId PageId, int SlotIndex) UnpackLocation(ulong location)
            => ((PageId)(long)(location >> 16), (int)(location & 0xFFFF));

        /// <summary>
        /// Gets the coordinator's record space over this storage's records. The double used to be
        /// the record space itself; both are abstract classes now, so it is split (plan C9).
        /// </summary>
        internal TransactionRecordSpace Records => _records ??= new RecordSpace(this);

        private RecordSpace? _records;

        private sealed class RecordSpace : TransactionRecordSpace
        {
            private readonly RollbackStorage _storage;

            internal RecordSpace(RollbackStorage storage)
            {
                _storage = storage;
            }

            protected override ReadOnlyMemory<byte> ReadCore(PageId pageId, int slotIndex) => _storage.Read(pageId, slotIndex);

            protected override void UpdateCore(StorageTransaction transaction, PageId pageId, int slotIndex, ReadOnlySpan<byte> record)
                => _storage.Update(transaction, pageId, slotIndex, record);

            protected override void DeleteCore(StorageTransaction transaction, PageId pageId, int slotIndex)
                => _storage.Delete(transaction, pageId, slotIndex);

            protected override ulong PackLocationCore(PageId pageId, int slotIndex) => _storage.PackLocation(pageId, slotIndex);

            protected override (PageId PageId, int SlotIndex) UnpackLocationCore(ulong location) => _storage.UnpackLocation(location);
        }

        private static FaultingMemoryStream Copy(byte[] bytes)
        {
            var stream = new FaultingMemoryStream();
            stream.Write(bytes);
            stream.Position = 0;
            return stream;
        }
    }
}
