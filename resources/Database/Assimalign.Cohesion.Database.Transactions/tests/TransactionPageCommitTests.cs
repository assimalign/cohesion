using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Checks the journal, row ledger, locks and publication at each outcome of a commit with pages.
/// </summary>
[Collection(nameof(TransactionEventSourceCollection))]
public sealed class TransactionPageCommitTests
{
    private static readonly LockResource _entry = LockResource.Entry(7, 1);
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: pages alone use the reserved number and one confirmed commit")]
    [InlineData(StorageCommitDurability.Synchronous, false)]
    [InlineData(StorageCommitDurability.Synchronous, true)]
    [InlineData(StorageCommitDurability.Grouped, false)]
    [InlineData(StorageCommitDurability.Grouped, true)]
    public async Task CommitAsync_PagesAlone_ShouldConfirmOneAdoptedCommitAsync(
        StorageCommitDurability policy, bool blocking)
    {
        // Arrange
        using var storage = new UndoTestStorage { CommitDurability = policy };
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        writer.BlockingCaller = blocking;
        int groups = 0;
        storage.OnCommitPending = () => { if (storage.FlushPendingCommits()) { groups++; } };
        using var events = new EventSourceRecorder(TransactionEventSource.Log, EventLevel.Verbose);
        long sequence = (long)writer.Sequence.Value;
        long adopted = 0, confirmed = 0;
        int publications = 0;

        // Act
        await coordinator.CommitAsync(writer, bracket =>
        {
            adopted = bracket.Sequence;
            storage.Insert(bracket, Record(TransactionSequence.None, 1));
        }, () =>
        {
            confirmed = storage.Log.DurableLsn;
            publications++;
        }, CancellationToken.None);

        // Assert
        adopted.ShouldBe(sequence);
        var records = storage.Log.ReadAll();
        records.ShouldAllBe(record => record.TransactionSequence == sequence);
        records.ShouldNotContain(record => record.Type == JournalRecordType.BeginTransaction);
        records.ShouldContain(record => record.Type == JournalRecordType.PageDelta);
        records.Where(record => record.Type == JournalRecordType.CommitTransaction).ShouldHaveSingleItem();
        records[^1].Type.ShouldBe(JournalRecordType.CommitTransaction);
        confirmed.ShouldBe(storage.Log.LastLsn);
        groups.ShouldBe(policy == StorageCommitDurability.Grouped ? 1 : 0);
        publications.ShouldBe(1);
        AssertEnded(coordinator, writer, TransactionState.Committed);
        AssertOutcomeEvent(events, writer, 2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: memory storage drains the journal before publication without a durable flush")]
    public async Task CommitAsync_MemoryStorage_ShouldDrainWithoutDurableFlushAsync()
    {
        // Arrange
        using var storage = new PageCommitMemoryStorage(StorageCommitDurability.None);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, new UndoMarkerDriver());
        var writer = await BeginLockedAsync(coordinator);
        long written = 0;

        // Act
        await coordinator.CommitAsync(writer, storage.Insert, () => written = storage.Log.WrittenLsn,
            CancellationToken.None);

        // Assert
        written.ShouldBeGreaterThan(0);
        written.ShouldBe(storage.Log.LastLsn);
        storage.Log.DurableLsn.ShouldBe(0);
        TransactionRecovery.Analyze(storage.Log).Committed.ShouldContain(writer.Sequence);
        AssertEnded(coordinator, writer, TransactionState.Committed);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: a journal without durable flush refuses durable confirmation before append")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    public async Task CommitAsync_UnsupportedDurability_ShouldAbortBeforeCommitRecordAsync(
        StorageCommitDurability policy)
    {
        // Arrange
        using var storage = new PageCommitMemoryStorage(policy);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, new UndoMarkerDriver());
        var writer = await BeginLockedAsync(coordinator);
        bool published = false;

        // Act
        var error = await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(writer, storage.Insert, () => published = true, CancellationToken.None));

        // Assert
        error.InnerException.ShouldBeOfType<NotSupportedException>();
        storage.Log.ReadAll().ShouldNotContain(record => record.Type == JournalRecordType.CommitTransaction);
        storage.IsOffline.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
        published.ShouldBeFalse();
        AssertEnded(coordinator, writer, TransactionState.Faulted);
        // Disable the shutdown checkpoint on this deliberately misconfigured file set.
        storage.TakeOffline(StorageOfflineCause.ProvisioningFailure, nameof(policy), error);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: failure before the record restores the stamp before undoing the row")]
    [InlineData("write")]
    [InlineData("other transaction")]
    [InlineData("other storage")]
    [InlineData("page delta")]
    public async Task CommitAsync_PreRecordFailure_ShouldRollBackPagesBeforeRowsAsync(string source)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        var location = await InsertRowAsync(coordinator, storage, writer);
        Exception failure = new IOException();
        if (source == "other transaction") { failure = new TransactionCommitUnconfirmedException(source); }
        if (source == "other storage")
        {
            using var other = new UndoTestStorage();
            other.TakeOffline(StorageOfflineCause.ProvisioningFailure, source, failure);
            failure = StorageOfflineException.CommitUnconfirmed(other.OfflineError!);
        }
        using var events = new EventSourceRecorder(TransactionEventSource.Log, EventLevel.Verbose);
        bool published = false;
        StorageTransaction? attempted = null;
        void Write(StorageTransaction bracket)
        {
            attempted = bracket;
            // Logical undo skips this record unless physical rollback restores its writer.
            storage.Update(bracket, location, Record(TransactionSequence.None, 2));
            if (source != "page delta") { throw failure; }
            storage.CheckpointJournalSize = 1;
            storage.OnCheckpointNeeded = () =>
            {
                storage.CheckpointJournalSize = 0;
                storage.OnCheckpointNeeded = null;
                throw failure;
            };
        }

        // Act
        var error = await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(writer, Write, () => published = true, CancellationToken.None));

        // Assert
        error.InnerException.ShouldBeSameAs(failure);
        attempted.ShouldNotBeNull().IsActive.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
        storage.IsOffline.ShouldBeFalse();
        published.ShouldBeFalse();
        var (page, slot) = UndoTestStorage.Unpack(location);
        storage.TryReadRecord(page, slot, out _).ShouldBeFalse();
        var records = storage.Log.ReadAll();
        records.Where(r => r.TransactionSequence == (long)writer.Sequence.Value)
            .Select(r => r.Type).Where(t => t != JournalRecordType.PageDelta)
            .ShouldBe([JournalRecordType.BeginTransaction, JournalRecordType.RollbackTransaction,
                JournalRecordType.RollbackTransaction]);
        records[^2].Type.ShouldBe(JournalRecordType.CommitTransaction);
        AssertEnded(coordinator, writer, TransactionState.Faulted);
        AssertOutcomeEvent(events, writer, 4);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: a written record always ends committed even if the caller gets a failure")]
    [InlineData("flush", false)]
    [InlineData("flush", true)]
    [InlineData("append notification", false)]
    [InlineData("publication", false)]
    [InlineData("group signal", false)]
    public async Task CommitAsync_PostRecordFailure_ShouldPublishFenceAndReleaseAsync(string source, bool blocking)
    {
        // Arrange
        var point = new CrashPoint { CountFlushes = true };
        using var storage = new UndoTestStorage(point: point);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        writer.BlockingCaller = blocking;
        ulong location = await InsertRowAsync(coordinator, storage, writer);
        using var events = new EventSourceRecorder(TransactionEventSource.Log, EventLevel.Verbose);
        var failure = new IOException();
        int publications = 0;
        if (source == "flush")
        {
            point.CrashWhen = (file, operation, _, _) =>
                file == "journal" && operation == "Sync" ? throw failure : false;
        }
        void FailAfterAppend()
        {
            storage.Log.EnsureDurable(storage.Log.LastLsn);
            throw failure;
        }
        if (source == "group signal")
        {
            storage.CommitDurability = StorageCommitDurability.Grouped;
            storage.OnCommitPending = FailAfterAppend;
        }
        void Write(StorageTransaction bracket)
        {
            storage.Update(bracket, location, Record(writer.Sequence, 2));
            if (source == "append notification")
            {
                // The first signal follows the one delta. Rearm it for the commit frame.
                storage.CheckpointJournalSize = 1;
                storage.OnCheckpointNeeded = () => storage.OnCheckpointNeeded = FailAfterAppend;
            }
        }
        void Publish()
        {
            publications++;
            if (source == "publication") { throw failure; }
        }

        // Act
        var error = await Should.ThrowAsync<TransactionCommitUnconfirmedException>(async () =>
            await coordinator.CommitAsync(writer, Write, Publish, CancellationToken.None));

        // Assert
        var offline = StorageOfflineException.Find(error).ShouldNotBeNull();
        offline.InnerException.ShouldBeSameAs(failure);
        offline.Cause.ShouldBe(source is "publication" or "group signal"
            ? StorageOfflineCause.ProvisioningFailure : StorageOfflineCause.JournalFlush);
        if (source == "publication") { offline.CommitRecordWritten.ShouldBeTrue(); }
        publications.ShouldBe(1);
        storage.IsOffline.ShouldBeTrue();
        storage.HasActiveTransactions.ShouldBeFalse();
        AssertEnded(coordinator, writer, TransactionState.Committed);
        AssertOutcomeEvent(events, writer, 5);

        // The write-through test medium keeps even a failed flush's bytes.
        using var reopened = new UndoTestStorage(image: storage.Capture());
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        recovered.AnalyzeAndScrub().Committed.ShouldContain(writer.Sequence);
        reopened.Read(location).ToArray().ShouldBe(Record(writer.Sequence, 2));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: a synchronous follower suspends and publishes once on either flush outcome")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_SynchronousFollower_ShouldSuspendUntilOutcomeAsync(bool fail)
    {
        // Arrange
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var failure = new IOException();
        bool armed = false;
        int flushes = 0;
        var point = new CrashPoint
        {
            Flushed = (file, durable) =>
            {
                if (!armed || file != "journal" || !durable || Interlocked.Increment(ref flushes) != 1) { return; }
                started.Set();
                if (!release.Wait(_timeout)) { throw new TimeoutException(); }
                if (fail) { throw failure; }
            }
        };
        using var storage = new UndoTestStorage(point: point);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var first = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await coordinator.ApplyStatementAsync(first, static _ => 0, CancellationToken.None);
        var writer = await BeginLockedAsync(coordinator);
        var location = await InsertRowAsync(coordinator, storage, writer);
        int publications = 0;

        // Act
        armed = true;
        var leader = DedicatedTestTask.Run(async () => await coordinator.CommitAsync(first, CancellationToken.None));
        Task follower;
        try
        {
            started.Wait(_timeout).ShouldBeTrue();
            follower = coordinator.CommitAsync(writer,
                bracket => storage.Update(bracket, location, Record(writer.Sequence, 2)),
                () => Interlocked.Increment(ref publications), CancellationToken.None).AsTask();
            follower.IsCompleted.ShouldBeFalse();
            storage.HasActiveTransactions.ShouldBeFalse();
            storage.Log.WrittenLsn.ShouldBeLessThan(storage.Log.LastLsn);
            writer.State.ShouldBe(TransactionState.Active);
            coordinator.LockManager.HeldModes(writer.Sequence, _entry).ShouldNotBe((byte)0);
            Volatile.Read(ref publications).ShouldBe(0);
        }
        finally { release.Set(); }
        if (fail)
        {
            await Should.ThrowAsync<TransactionCommitUnconfirmedException>(leader.WaitAsync(_timeout));
            var error = await Should.ThrowAsync<TransactionCommitUnconfirmedException>(follower.WaitAsync(_timeout));
            StorageOfflineException.Find(error).ShouldNotBeNull().InnerException.ShouldBeSameAs(failure);
        }
        else { await Task.WhenAll(leader, follower).WaitAsync(_timeout); }

        // Assert
        flushes.ShouldBe(fail ? 1 : 2);
        publications.ShouldBe(1);
        first.State.ShouldBe(TransactionState.Committed);
        AssertEnded(coordinator, writer, TransactionState.Committed);

        // The first flush includes the statement. Only the second carries the follower's commit.
        using var reopened = new UndoTestStorage(image: storage.Capture());
        await using var recovered = new TransactionCoordinator(reopened, reopened.Log, reopened.Records);
        var plan = recovered.AnalyzeAndScrub();
        plan.Committed.ShouldContain(first.Sequence);
        plan.Committed.Contains(writer.Sequence).ShouldBe(!fail);
        var (page, slot) = UndoTestStorage.Unpack(location);
        reopened.TryReadRecord(page, slot, out var row).ShouldBe(!fail);
        if (!fail) { row.ToArray().ShouldBe(Record(writer.Sequence, 2)); }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: invalid arguments, foreign contexts, views and ended transactions cannot run callbacks")]
    public async Task CommitAsync_InvalidRequest_ShouldRefuseBeforeOpeningBracketAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        await using var foreign = TransactionManager.Create(new LockManager(), VersionStore.CreateInMemory());
        var other = await foreign.BeginAsync(cancellationToken: CancellationToken.None);
        var writer = await BeginLockedAsync(coordinator);
        other.Sequence.ShouldBe(writer.Sequence);
        int callbacks = 0;
        void Write(StorageTransaction bracket) => callbacks++;
        void Publish() => callbacks++;
        var view = writer.PinStatementSnapshot();
        long before = storage.Log.LastLsn;

        // Act
        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await coordinator.CommitAsync(null!, Write, Publish, CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await coordinator.CommitAsync(writer, null!, Publish, CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(async () =>
            await coordinator.CommitAsync(writer, Write, null!, CancellationToken.None));
        await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(other, Write, Publish, CancellationToken.None));
        await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(view, Write, Publish, CancellationToken.None));

        // Assert
        writer.State.ShouldBe(TransactionState.Active);
        other.State.ShouldBe(TransactionState.Active);
        coordinator.GetOpenContexts().ShouldHaveSingleItem().ShouldBeSameAs(writer);
        await coordinator.RollbackAsync(writer, CancellationToken.None);
        await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(writer, Write, Publish, CancellationToken.None));
        await coordinator.DisposeAsync();
        await Should.ThrowAsync<ObjectDisposedException>(async () =>
            await coordinator.CommitAsync(writer, Write, Publish, CancellationToken.None));
        storage.Log.LastLsn.ShouldBe(before);
        callbacks.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: refusing an ended context releases its snapshot floor")]
    public async Task CommitAsync_AlreadyEndedByManager_ShouldUnlistWithoutWritingAsync()
    {
        // Arrange. A writer remains listed between the manager's end and the coordinator's cleanup.
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        await coordinator.ApplyStatementAsync(writer, static _ => 0, CancellationToken.None);
        await coordinator.Manager.RollbackAsync(writer, CancellationToken.None);
        coordinator.GetOpenContexts().ShouldHaveSingleItem().ShouldBeSameAs(writer);
        coordinator.PruneBound.ShouldBe(writer.Sequence);
        long before = storage.Log.LastLsn;
        int callbacks = 0;

        // Act
        await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(writer, _ => callbacks++, () => callbacks++, CancellationToken.None));

        // Assert
        callbacks.ShouldBe(0);
        storage.Log.LastLsn.ShouldBe(before);
        coordinator.GetOpenContexts().ShouldBeEmpty();
        coordinator.PruneBound.ShouldBeGreaterThan(writer.Sequence);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: an offline storage refuses both callbacks and retains its cause")]
    public async Task CommitAsync_OfflineStorage_ShouldRefuseBeforeWriteAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        var failure = new IOException();
        storage.TakeOffline(StorageOfflineCause.CheckpointFailures, nameof(failure), failure);
        int callbacks = 0;

        // Act
        var error = await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.CommitAsync(writer, _ => callbacks++, () => callbacks++, CancellationToken.None));

        // Assert
        StorageOfflineException.Find(error).ShouldNotBeNull().InnerException.ShouldBeSameAs(failure);
        callbacks.ShouldBe(0);
        AssertEnded(coordinator, writer, TransactionState.Faulted);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: cancellation matters only before the claim and a claimed end drains the statement")]
    public async Task CommitAsync_CancellationAroundClaim_ShouldDrainOnlyTheStartedCommitAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        using var cancellation = new CancellationTokenSource();
        int callbacks = 0;
        void Write(StorageTransaction bracket) => callbacks++;
        void Publish() => callbacks++;
        var early = new CancellationToken(canceled: true);
        var error = await Should.ThrowAsync<OperationCanceledException>(async () =>
            await coordinator.CommitAsync(writer, Write, Publish, early));
        error.CancellationToken.ShouldBe(early);
        writer.State.ShouldBe(TransactionState.Active);
        coordinator.LockManager.HeldModes(writer.Sequence, _entry).ShouldNotBe((byte)0);
        storage.Log.LastLsn.ShouldBe(0);
        var owner = coordinator.Manager.EnterApply(writer);

        // Act
        var commit = coordinator.CommitAsync(writer, Write, Publish, cancellation.Token).AsTask();
        try
        {
            cancellation.Cancel();
            commit.IsCompleted.ShouldBeFalse();
            callbacks.ShouldBe(0);
            await Should.ThrowAsync<TransactionAbortedException>(async () =>
                await coordinator.CommitAsync(writer, Write, Publish, CancellationToken.None));
        }
        finally { owner.ExitApply(); }
        await commit.WaitAsync(_timeout);

        // Assert
        callbacks.ShouldBe(2);
        AssertEnded(coordinator, writer, TransactionState.Committed);
        TransactionRecovery.Analyze(storage.Log).Committed.ShouldContain(writer.Sequence);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Page commit: failed compensation during drain leaves the owner with rollback or disposal")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_CompensationFailsDuringDrain_ShouldRefuseBothCallbacksAsync(bool dispose)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginLockedAsync(coordinator);
        var owner = coordinator.Manager.EnterApply(writer);
        Task? closing = null;
        if (dispose)
        {
            coordinator.Manager.FailedCompensationDrained = () => closing = coordinator.DisposeAsync().AsTask();
        }
        int callbacks = 0;

        // Act
        var commit = coordinator.CommitAsync(writer, _ => callbacks++, () => callbacks++, CancellationToken.None);
        owner.MarkPartialUndoPending();
        owner.ExitApply();

        // Assert
        if (dispose)
        {
            await Should.ThrowAsync<TransactionAbortedException>(commit.AsTask().WaitAsync(_timeout));
            await closing.ShouldNotBeNull().WaitAsync(_timeout);
            AssertEnded(coordinator, writer, TransactionState.Faulted);
        }
        else
        {
            var refusal = await Should.ThrowAsync<TransactionUndoException>(commit.AsTask().WaitAsync(_timeout));
            refusal.Code.ShouldBe("CK04009");
            writer.State.ShouldBe(TransactionState.Active);
            coordinator.LockManager.HeldModes(writer.Sequence, _entry).ShouldNotBe((byte)0);
            await coordinator.RollbackAsync(writer, CancellationToken.None);
            AssertEnded(coordinator, writer, TransactionState.RolledBack);
        }
        callbacks.ShouldBe(0);
        TransactionRecovery.Analyze(storage.Log).Aborted.ShouldContain(writer.Sequence);
    }

    private static async ValueTask<TransactionContext> BeginLockedAsync(TransactionCoordinator coordinator,
        CancellationToken cancellationToken = default)
    {
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, cancellationToken);
        await coordinator.LockManager.AcquireAsync(writer.Sequence, _entry, LockMode.Exclusive, cancellationToken);
        return writer;
    }

    private static ValueTask<ulong> InsertRowAsync(TransactionCoordinator coordinator, UndoTestStorage storage,
        TransactionContext writer, CancellationToken cancellationToken = default)
        => coordinator.ApplyStatementAsync(writer, bracket =>
        {
            var (page, slot) = storage.Insert(bracket, Record(writer.Sequence, 1));
            coordinator.VersionStore.RecordCreated(writer.Sequence, page, slot);
            return UndoTestStorage.Pack(page, slot);
        }, cancellationToken);

    private static byte[] Record(TransactionSequence writer, byte value)
    {
        var record = new byte[RecordVersionStamp.HeaderSize + 1];
        RecordVersionStamp.WriteWriter(record, writer);
        record[^1] = value;
        return record;
    }

    private static void AssertEnded(TransactionCoordinator coordinator, TransactionContext writer, TransactionState state)
    {
        writer.State.ShouldBe(state);
        coordinator.LockManager.HeldModes(writer.Sequence, _entry).ShouldBe((byte)0);
        coordinator.Manager.IsTracked(writer.Sequence.Value).ShouldBeFalse();
        coordinator.GetOpenContexts().ShouldBeEmpty();
        coordinator.VersionStore.TrackedVersionCount.ShouldBe(0);
    }

    private static void AssertOutcomeEvent(EventSourceRecorder recorder, TransactionContext writer, int id)
    {
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
        var outcome = recorder.Events.Where(e => e.EventId is >= 2 and <= 5).ShouldHaveSingleItem();
        outcome.EventId.ShouldBe(id);
        outcome.Payload![1].ShouldBe((long)writer.Sequence.Value);
    }
}
