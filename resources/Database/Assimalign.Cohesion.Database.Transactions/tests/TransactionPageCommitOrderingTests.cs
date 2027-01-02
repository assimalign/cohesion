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
/// Stops a page commit on each side of the checkpoint and snapshot boundaries.
/// </summary>
[Collection(nameof(TransactionEventSourceCollection))]
public sealed class TransactionPageCommitOrderingTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(15);

    [Theory(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should defer BEGIN through the record and hand off the right writers")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_DeferredBegin_ShouldListOnlyTheFailedWriterAsync(bool refuseRecord)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records)
            { GuardIndependentWrites = true };
        using var events = new EventSourceRecorder(TransactionEventSource.Log, EventLevel.Verbose);
        var writer = await BeginWriterAsync(coordinator);
        long sequence = (long)writer.Sequence.Value;
        using var inside = new ManualResetEventSlim();
        using var written = new ManualResetEventSlim();
        using var beforeRecord = new ManualResetEventSlim();
        using var append = new ManualResetEventSlim();
        long[]? listed = null;
        bool published = false;
        var refusal = new IOException();
        coordinator.BeforeCheckpoint = writers => listed = writers;
        coordinator.BeforeCommitRecord = owner =>
        {
            owner.ShouldBe(sequence);
            beforeRecord.Set();
            append.Wait(_timeout).ShouldBeTrue();
            if (refuseRecord) { throw refusal; }
        };

        // Act. Each request must reach the same holder, including at the last fallible step.
        var commit = DedicatedTestTask.Run(async () => await coordinator.CommitAsync(writer, bracket =>
        {
            bracket.Sequence.ShouldBe(sequence);
            storage.Insert(bracket, new byte[RecordVersionStamp.HeaderSize]);
            Should.Throw<StorageTransactionException>(() => coordinator.Checkpoint());
            inside.Set();
            written.Wait(_timeout).ShouldBeTrue();
        }, () => published = true, CancellationToken.None));
        try
        {
            inside.Wait(_timeout).ShouldBeTrue();
            coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeFalse();
            written.Set();
            beforeRecord.Wait(_timeout).ShouldBeTrue();
            coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeFalse();
            listed.ShouldBeNull();
            published.ShouldBeFalse();
        }
        finally { written.Set(); append.Set(); }

        // Assert. The handoff runs at permit release, before a failed commit starts row undo.
        if (refuseRecord)
        {
            var error = await Should.ThrowAsync<TransactionAbortedException>(commit.WaitAsync(_timeout));
            error.InnerException.ShouldBeSameAs(refusal);
            writer.State.ShouldBe(TransactionState.Faulted);
        }
        else { await commit.WaitAsync(_timeout); }
        listed.ShouldNotBeNull().ShouldBe(refuseRecord ? new[] { sequence } : []);
        published.ShouldBe(!refuseRecord);
        events.Events.Count(e => e.EventId == 21 && e.Payload![1] is "PageCommit"
            && (long)e.Payload[2]! == sequence).ShouldBe(2);
        coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should pass a pause and hand BEGIN to the waiting checkpoint")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_AdmissionPaused_ShouldFinishBeforeCheckpointWriteAsync(bool blocking)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator);
        writer.BlockingCaller = blocking;
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        long[]? listed = null;
        coordinator.BeforeCheckpoint = writers => listed = writers;
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();
        var parked = gate.WaitForAdmissionAsync(cancellationToken: CancellationToken.None).AsTask();
        bool published = false;

        // Act. No worker can run WRITE until this commit has returned.
        var commit = DedicatedTestTask.Run(async () => await coordinator.CommitAsync(writer,
            bracket => storage.Insert(bracket, new byte[RecordVersionStamp.HeaderSize]),
            () => published = true, CancellationToken.None));
        try
        {
            await commit.WaitAsync(_timeout);
            published.ShouldBeTrue();
            listed.ShouldNotBeNull().ShouldBeEmpty();
            parked.IsCompleted.ShouldBeFalse();
            coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeTrue();
            await parked.WaitAsync(_timeout);
        }
        finally { gate.JournalSizeLimit = 0; }

        // Assert
        gate.IsAdmissionPaused.ShouldBeFalse();
        writer.State.ShouldBe(TransactionState.Committed);
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should let checkpoint BEGIN pass a commit waiting for admission")]
    public async Task CommitAsync_WaitingForPermit_ShouldLetBeginListTheWriterAndCloseWaitAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writer = await BeginWriterAsync(coordinator);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        long[]? listed = null;
        coordinator.BeforeCheckpoint = writers => listed = writers;
        bool published = false;
        using var caller = new CancellationTokenSource();

        // Act. The current holder has to take the lifecycle monitor at release while
        // the already claimed commit waits behind it. Closing must join that commit.
        gate.Wait();
        Task commit;
        Task closing;
        try
        {
            commit = coordinator.CommitAsync(writer, static _ => { }, () => published = true, caller.Token).AsTask();
            commit.IsCompleted.ShouldBeFalse();
            caller.Cancel();
            coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeFalse();
            closing = coordinator.DisposeAsync().AsTask();
            closing.IsCompleted.ShouldBeFalse();
        }
        finally { gate.Release(); }
        await Task.WhenAll(commit, closing).WaitAsync(_timeout);

        // Assert
        listed.ShouldNotBeNull().ShouldBe([(long)writer.Sequence.Value]);
        published.ShouldBeTrue();
        writer.State.ShouldBe(TransactionState.Committed);
        storage.HasActiveTransactions.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should admit BEGIN during confirmation and hold close until publication")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitAsync_AwaitingMedium_ShouldAllowBeginButDelayPublicationAndCloseAsync(bool blocking)
    {
        // Arrange. A grouped commit registers its LSN before it signals the worker.
        using var pending = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        using var storage = new UndoTestStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var reader = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var writer = await BeginWriterAsync(coordinator);
        writer.BlockingCaller = blocking;
        storage.CommitDurability = StorageCommitDurability.Grouped;
        storage.OnCommitPending = () =>
        {
            pending.Set();
            proceed.Wait(_timeout).ShouldBeTrue();
        };
        long[]? listed = null;
        coordinator.BeforeCheckpoint = writers => listed = writers;
        int publications = 0;

        // Act
        var commit = DedicatedTestTask.Run(async () => await coordinator.CommitAsync(writer,
            bracket => storage.Insert(bracket, new byte[RecordVersionStamp.HeaderSize]),
            () => Interlocked.Increment(ref publications), CancellationToken.None));
        Task closing;
        try
        {
            pending.Wait(_timeout).ShouldBeTrue();
            storage.Log.DurableLsn.ShouldBeLessThan(storage.Log.LastLsn);
            Volatile.Read(ref publications).ShouldBe(0);
            storage.HasActiveTransactions.ShouldBeFalse();
            reader.Snapshot.IsVisible(writer.Sequence).ShouldBeFalse();
            writer.State.ShouldBe(TransactionState.Active);
            coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeTrue();
            listed.ShouldNotBeNull().ShouldBeEmpty();
            closing = coordinator.DisposeAsync().AsTask();
            closing.IsCompleted.ShouldBeFalse();
        }
        finally { proceed.Set(); }
        await Task.WhenAll(commit, closing).WaitAsync(_timeout);

        // Assert
        writer.State.ShouldBe(TransactionState.Committed);
        publications.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should keep even a cached snapshot behind publication")]
    public async Task CommitAsync_Publishing_ShouldExcludeFreshAndCachedSnapshotsAsync()
    {
        // Arrange. Warm the lock-free reader path after the last begin.
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var reader = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var writer = await BeginWriterAsync(coordinator);
        reader.Snapshot.IsVisible(writer.Sequence).ShouldBeFalse();
        using var publishing = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        bool tracked = false;
        bool durable = false;
        var commit = DedicatedTestTask.Run(async () => await coordinator.CommitAsync(writer,
            bracket => storage.Insert(bracket, new byte[RecordVersionStamp.HeaderSize]),
            () =>
            {
                durable = storage.Log.DurableLsn == storage.Log.LastLsn;
                tracked = coordinator.Manager.IsTracked(writer.Sequence.Value);
                publishing.Set();
                proceed.Wait(_timeout).ShouldBeTrue();
            }, CancellationToken.None));

        // Act. Once the engine exposes the image, a fresh capture must wait for the
        // manager, including when the reader already has a published writer set.
        Task<TransactionSnapshot> snapshot;
        Task<TransactionContext> begin;
        try
        {
            publishing.Wait(_timeout).ShouldBeTrue();
            durable.ShouldBeTrue();
            tracked.ShouldBeTrue();
            // The checkpoint uses the log's writer list. It may retire the record
            // even while the manager keeps new snapshots behind publication.
            coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeTrue();
            Thread? capturing = null;
            Thread? beginning = null;
            snapshot = DedicatedTestTask.Run(() =>
            {
                Volatile.Write(ref capturing, Thread.CurrentThread);
                return reader.Snapshot;
            });
            begin = DedicatedTestTask.Run(async () =>
            {
                Volatile.Write(ref beginning, Thread.CurrentThread);
                return await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
            });
            SpinWait.SpinUntil(() => snapshot.IsCompleted || begin.IsCompleted ||
                (Blocked(Volatile.Read(ref capturing)) && Blocked(Volatile.Read(ref beginning))), _timeout).ShouldBeTrue();
            snapshot.IsCompleted.ShouldBeFalse();
            begin.IsCompleted.ShouldBeFalse();
        }
        finally { proceed.Set(); }

        // Assert
        await commit.WaitAsync(_timeout);
        (await snapshot.WaitAsync(_timeout)).IsVisible(writer.Sequence).ShouldBeTrue();
        (await begin.WaitAsync(_timeout)).Snapshot.IsVisible(writer.Sequence).ShouldBeTrue();

        static bool Blocked(Thread? thread) =>
            thread is not null && (thread.ThreadState & ThreadState.WaitSleepJoin) != 0;
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should confirm two page and ten ordinary commits with one group flush")]
    public async Task CommitAsync_MixedWriters_ShouldShareOneFlushAsync()
    {
        // Arrange
        int flushes = 0;
        var point = new CrashPoint
        {
            Flushed = (file, durable) =>
            {
                if (file == "journal" && durable) { Interlocked.Increment(ref flushes); }
            }
        };
        using var storage = new UndoTestStorage(point: point);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var writers = new TransactionContext[12];
        for (int i = 0; i < writers.Length; i++) { writers[i] = await BeginWriterAsync(coordinator); }
        using var pending = new CountdownEvent(writers.Length);
        storage.CommitDurability = StorageCommitDurability.Grouped;
        storage.GroupCommitWindow = _timeout + _timeout;
        storage.OnCommitPending = () => pending.Signal();
        int published = 0;
        int before = flushes;

        // Act. No committer can finish until every writer has registered its LSN.
        var commits = writers.Select((writer, i) => DedicatedTestTask.Run(async () =>
        {
            if (i < 2)
            {
                await coordinator.CommitAsync(writer,
                    bracket => storage.Insert(bracket, new byte[RecordVersionStamp.HeaderSize]),
                    () => Interlocked.Increment(ref published), CancellationToken.None);
            }
            else { await coordinator.CommitAsync(writer, CancellationToken.None); }
        })).ToArray();
        try
        {
            pending.Wait(_timeout).ShouldBeTrue();
            Volatile.Read(ref published).ShouldBe(0);
            writers.ShouldAllBe(writer => writer.State == TransactionState.Active);
            storage.FlushPendingCommits().ShouldBeTrue();
            await Task.WhenAll(commits).WaitAsync(_timeout);
        }
        finally
        {
            storage.GroupCommitWindow = TimeSpan.Zero;
            storage.FlushPendingCommits();
        }

        // Assert
        (flushes - before).ShouldBe(1);
        published.ShouldBe(2);
        writers.ShouldAllBe(writer => writer.State == TransactionState.Committed);
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - CommitAsync: Should release a freed page before confirmation and protect its reuse")]
    public async Task CommitAsync_PageReusedDuringConfirmation_ShouldRecoverNewOwnerAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var data = new byte[RecordVersionStamp.HeaderSize];
        PageId old;
        using (var seed = storage.BeginTransaction())
        {
            old = storage.Insert(seed, data, ownerId: 1).PageId;
            seed.Commit();
        }
        var freeing = await BeginWriterAsync(coordinator);
        var allocating = await BeginWriterAsync(coordinator);
        using var pending = new ManualResetEventSlim();
        storage.CommitDurability = StorageCommitDurability.Grouped;
        storage.GroupCommitWindow = _timeout + _timeout;
        storage.OnCommitPending = pending.Set;

        // Act. Allocate before anyone has forced the free.
        var commit = DedicatedTestTask.Run(async () => await coordinator.CommitAsync(freeing,
            bracket => storage.FreeOwnerPages(bracket, 1).ShouldBe(1), static () => { }, CancellationToken.None));
        try
        {
            pending.Wait(_timeout).ShouldBeTrue();
            long freeLsn = storage.Log.LastLsn;
            var reused = await coordinator.ApplyStatementAsync(allocating,
                bracket => storage.Insert(bracket, data, ownerId: 2), CancellationToken.None);
            reused.PageId.ShouldBe(old);
            storage.Log.DurableLsn.ShouldBeLessThan(freeLsn);
            storage.PageManager.FlushAll();
            storage.Log.DurableLsn.ShouldBeGreaterThan(freeLsn);
        }
        finally { storage.FlushPendingCommits(); }
        await commit.WaitAsync(_timeout);
        storage.CommitDurability = StorageCommitDurability.Synchronous;
        await coordinator.CommitAsync(allocating, CancellationToken.None);

        // Assert
        using var reopened = new UndoTestStorage(image: storage.Capture());
        reopened.GetOwnerPageCount(1).ShouldBe(0);
        reopened.GetOwnerPageCount(2).ShouldBe(1);
        reopened.TryReadRecord(old, 0, 2, out _).ShouldBeTrue();
    }

    private static async Task<TransactionContext> BeginWriterAsync(
        TransactionCoordinator coordinator, CancellationToken cancellationToken = default)
    {
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, cancellationToken);
        await coordinator.ApplyStatementAsync(writer, static _ => 0, cancellationToken);
        return writer;
    }
}
