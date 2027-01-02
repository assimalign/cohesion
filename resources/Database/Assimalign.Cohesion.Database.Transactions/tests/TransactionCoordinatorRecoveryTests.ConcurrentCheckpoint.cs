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
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public partial class TransactionCoordinatorRecoveryTests
{
    [Theory(DisplayName = "Cohesion Test [Transactions] - Close withdraws a queued BEGIN or joins its running worker")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DisposeAsync_DeferredCheckpoint_ShouldStopBeforeHeader(bool running, bool offline)
    {
        // Arrange
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        gate.JournalSizeLimit = 1024 * 1024;
        storage.CheckpointJournalSize = 1;
        using (gate.Enter("Seed"))
        {
            using var setup = storage.BeginTransaction();
            storage.Insert(setup, Stamped(TransactionSequence.None, TransactionSequence.None));
            setup.Commit();
        }
        var journal = storage.Log;
        long written = journal.WrittenLsn;
        journal.LastLsn.ShouldBeGreaterThan(written);
        int headers = 0;
        data.BeforeWrite = () =>
        {
            if (data.Position < Page.Size) { Interlocked.Increment(ref headers); return; }
            entered.Set();
            release.Wait(guard.Token);
        };
        var worker = running ? DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token)) : null;
        try
        {
            if (running) { entered.Wait(guard.Token); }
            if (offline)
            {
                storage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Fenced before worker pickup.",
                    new IOException("Worker stopped.")).ShouldBeTrue();
                gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
            }

            // Act
            var close = coordinator.DisposeAsync().AsTask();
            if (running) { close.IsCompleted.ShouldBeFalse(); }
            release.Set();
            await close.WaitAsync(guard.Token);

            // Assert
            if (worker is not null) { (await worker.WaitAsync(guard.Token)).ShouldBeFalse(); }
            else { journal.WrittenLsn.ShouldBe(written); }
            Volatile.Read(ref headers).ShouldBe(0);
            if (!offline)
            {
                await using var next = new TransactionCoordinator(storage, storage.Log, storage.Records);
                next.Checkpoint(guard.Token);
                Volatile.Read(ref headers).ShouldBe(1);
            }
        }
        finally
        {
            release.Set();
            if (worker is not null) { await worker.WaitAsync(guard.Token); }
            data.BeforeWrite = null;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - Logical commits and readers progress while a lane writes a page or the header")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryCheckpoint_BlockedWriteOrEnd_ShouldAdmitAndConfirmASecondInterval(bool header)
    {
        // Arrange
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int begins = 0;
        int signals = 0;
        coordinator.BeforeCheckpoint = _ => Interlocked.Increment(ref begins);
        storage.OnCheckpointNeeded = () => Interlocked.Increment(ref signals);
        storage.CheckpointJournalSize = 1;
        (PageId PageId, int SlotIndex) row;
        using (gate.Enter("Catalog"))
        {
            using var setup = storage.BeginTransaction();
            row = storage.Insert(setup, Stamped(TransactionSequence.None, TransactionSequence.None));
            setup.Commit();
        }
        storage.Log.LastLsn.ShouldBeGreaterThan(storage.Log.WrittenLsn);
        storage.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeTrue();
        data.BeforeWrite = () =>
        {
            if (header ? data.Position >= Page.Size : data.Position != (long)row.PageId * Page.Size) { return; }
            entered.Set();
            release.Wait(guard.Token);
        };
        var checkpoint = DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token));
        TransactionSequence sequence;
        int signalsBeforeEnd;
        try
        {
            entered.Wait(guard.Token);

            // Act
            sequence = await DedicatedTestTask.Run(async () =>
            {
                var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, guard.Token);
                await coordinator.ApplyStatementAsync(writer, bracket =>
                {
                    storage.Update(bracket, row.PageId, row.SlotIndex, Stamped(writer.Sequence, TransactionSequence.None));
                    return 0;
                }, guard.Token);
                await coordinator.CommitAsync(writer, guard.Token);
                var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, guard.Token);
                storage.Read(row.PageId, row.SlotIndex).ToArray().ShouldBe(Stamped(writer.Sequence, TransactionSequence.None));
                await coordinator.CommitAsync(reader, guard.Token);
                return writer.Sequence;
            }).WaitAsync(guard.Token);

            // Assert the old interval still counts toward the pause. A second
            // lane cannot take the continuation or cut a new interval early.
            coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token).ShouldBeFalse();
            Volatile.Read(ref begins).ShouldBe(1);
            storage.JournalBytesSinceCheckpoint.ShouldBeGreaterThan(0);
            gate.JournalSizeLimit = 2 * (storage.JournalBytesSinceCheckpoint + 1);
            gate.ObserveAdmissionPause().ShouldBeTrue();
            signalsBeforeEnd = Volatile.Read(ref signals);
        }
        finally
        {
            data.BeforeWrite = null;
            release.Set();
            (await checkpoint.WaitAsync(guard.Token)).ShouldBeTrue();
        }

        // Assert the new commit belongs to the next interval and END woke a
        // worker even if the size signal was consumed while its lane was busy.
        gate.IsAdmissionPaused.ShouldBeFalse();
        Volatile.Read(ref signals).ShouldBeGreaterThan(signalsBeforeEnd);
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeTrue();
        TransactionRecovery.Analyze(storage.Log).Committed.ShouldContain(sequence);
        coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token).ShouldBeTrue();
        Volatile.Read(ref begins).ShouldBe(2);
        storage.JournalBytesRetained.ShouldBe(0);
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - A deferred BEGIN can finish while the next bracket owns admission")]
    public async Task TryCheckpoint_BracketAfterHandoff_ShouldNotBlockTheWorker()
    {
        // Arrange
        using var storage = CoordinatorStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int signals = 0;
        storage.OnCheckpointNeeded = () => Interlocked.Increment(ref signals);
        gate.Wait(guard.Token, "Catalog");
        try
        {
            (await DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token))
                .WaitAsync(guard.Token)).ShouldBeFalse();
        }
        finally { gate.Release(); }
        Volatile.Read(ref signals).ShouldBe(1);
        long point = storage.Log.LastLsn;
        point.ShouldBeGreaterThan(storage.Log.WrittenLsn);

        // Act
        gate.Wait(guard.Token, "Next");
        try
        {
            using var bracket = storage.BeginTransaction();
            (await DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token))
                .WaitAsync(guard.Token)).ShouldBeTrue();

            // Assert
            storage.Log.DurableLsn.ShouldBeGreaterThanOrEqualTo(point);
            Volatile.Read(ref signals).ShouldBe(1);
            bracket.Commit();
        }
        finally { gate.Release(); }
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - An explicit checkpoint ends an earlier one first and then covers everything before the call")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_BehindAnEarlierOne_ShouldBeginItsOwn(bool running)
    {
        // Arrange. The earlier checkpoint has begun. Its WRITE waits for a worker, or stands still in one.
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int begins = 0;
        coordinator.BeforeCheckpoint = _ => Interlocked.Increment(ref begins);
        (PageId PageId, int SlotIndex) row;
        using (gate.Enter("Seed"))
        {
            using var setup = storage.BeginTransaction();
            row = storage.Insert(setup, Stamped(TransactionSequence.None, TransactionSequence.None));
            setup.Commit();
        }
        if (running)
        {
            data.BeforeWrite = () =>
            {
                if (data.Position < Page.Size) { return; }
                entered.Set();
                release.Wait(guard.Token);
            };
        }
        else { gate.Wait(guard.Token, "Catalog"); }
        var earlier = DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token));
        if (running) { entered.Wait(guard.Token); }
        else
        {
            try { (await earlier.WaitAsync(guard.Token)).ShouldBeFalse(); }
            finally { gate.Release(); }
        }
        Volatile.Read(ref begins).ShouldBe(1);
        using (gate.Enter("Change"))
        {
            using var change = storage.BeginTransaction();
            storage.Update(change, row.PageId, row.SlotIndex, Stamped(new TransactionSequence(1), TransactionSequence.None));
            change.Commit();
        }

        // Act
        var call = DedicatedTestTask.Run(() => { coordinator.Checkpoint(guard.Token); return true; });
        try
        {
            if (running) { (await Task.WhenAny(call, Task.Delay(150, guard.Token))).ShouldNotBeSameAs(call); }
        }
        finally
        {
            data.BeforeWrite = null;
            release.Set();
            (await earlier.WaitAsync(guard.Token)).ShouldBe(running);
        }
        await call.WaitAsync(guard.Token);

        // Assert
        Volatile.Read(ref begins).ShouldBe(2);
        storage.JournalBytesRetained.ShouldBe(0);
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - A failed WRITE stays due and explains a pause until a later call succeeds")]
    public async Task TryCheckpoint_FailedWrite_ShouldStayDueUntilALaterCallSucceeds()
    {
        // Arrange
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using var recorder = new EventSourceRecorder(TransactionEventSource.Log, EventLevel.Verbose);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using (gate.Enter("Seed"))
        {
            using var setup = storage.BeginTransaction();
            storage.Insert(setup, Stamped(TransactionSequence.None, TransactionSequence.None));
            setup.Commit();
        }
        var failure = new IOException("injected");
        data.BeforeWrite = () => throw failure;

        // Act
        Should.Throw<IOException>(() => coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None)).ShouldBeSameAs(failure);

        // Assert. BEGIN has reset the storage's own triggers, so only the gate still knows of the work.
        storage.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeTrue();
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();
        recorder.Events.Single(e => e.EventId == 23 && Equals(e.Payload![0], (string)storage.Name)).Payload![1].ShouldBe("CheckpointFailure");
        data.BeforeWrite = null;
        coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeTrue();
        gate.IsAdmissionPaused.ShouldBeFalse();
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - A BEGIN that a bracket outside the gate refuses stays due until the bracket has ended")]
    public async Task TryCheckpoint_BracketOpenOutsideTheGate_ShouldStayDueUntilItEnds()
    {
        // Arrange
        using var storage = CoordinatorStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using var recorder = new EventSourceRecorder(TransactionEventSource.Log, EventLevel.Verbose);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using (gate.Enter("Seed"))
        {
            using var setup = storage.BeginTransaction();
            storage.Insert(setup, Stamped(TransactionSequence.None, TransactionSequence.None));
            setup.Commit();
        }
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
        using var outside = storage.BeginTransaction();

        // Act
        Should.Throw<StorageTransactionException>(() => coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None));

        // Assert. A pause that opens now names the bracket as its reason.
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeTrue();
        gate.JournalSizeLimit = 2;
        gate.ObserveAdmissionPause().ShouldBeTrue();
        recorder.Events.Single(e => e.EventId == 23 && Equals(e.Payload![0], (string)storage.Name)).Payload![1].ShouldBe("BracketOpen");
        outside.Rollback();
        coordinator.TryCheckpoint(TimeSpan.Zero, CancellationToken.None).ShouldBeTrue();
        gate.IsAdmissionPaused.ShouldBeFalse();
        gate.IsCheckpointDue(TimeSpan.MaxValue).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - A releasing holder leaves BEGIN to an explicit call that already waits")]
    public async Task Release_ExplicitCheckpointWaits_ShouldNotBeginForIt()
    {
        // Arrange
        using var storage = CoordinatorStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int begins = 0;
        coordinator.BeforeCheckpoint = _ => Interlocked.Increment(ref begins);
        gate.Wait(guard.Token, "Catalog");
        var call = DedicatedTestTask.Run(() => { coordinator.Checkpoint(guard.Token); return true; });
        try
        {
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, TimeSpan.FromSeconds(20)).ShouldBeTrue();
            (await DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token))
                .WaitAsync(guard.Token)).ShouldBeFalse();
        }

        // Act
        finally { gate.Release(); }
        await call.WaitAsync(guard.Token);

        // Assert
        Volatile.Read(ref begins).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - A lane that gets the gate behind another BEGIN leaves that checkpoint to its owner")]
    public async Task TryCheckpoint_GateFreedByAnotherBegin_ShouldReturnWithoutASecondOne()
    {
        // Arrange. The first lane stands still in BEGIN, under the gate, and later in its WRITE.
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var entered = new ManualResetEventSlim();
        using var begin = new ManualResetEventSlim();
        using var write = new ManualResetEventSlim();
        int begins = 0;
        using (gate.Enter("Seed"))
        {
            using var setup = storage.BeginTransaction();
            storage.Insert(setup, Stamped(TransactionSequence.None, TransactionSequence.None));
            setup.Commit();
        }
        coordinator.BeforeCheckpoint = _ =>
        {
            Interlocked.Increment(ref begins);
            entered.Set();
            begin.Wait(guard.Token);
        };
        data.BeforeWrite = () => write.Wait(guard.Token);
        var first = DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, guard.Token));
        try
        {
            entered.Wait(guard.Token);
            var second = DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.FromSeconds(20), guard.Token));
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, TimeSpan.FromSeconds(20)).ShouldBeTrue();

            // Act
            begin.Set();

            // Assert
            (await second.WaitAsync(guard.Token)).ShouldBeFalse();
            first.IsCompleted.ShouldBeFalse();
            Volatile.Read(ref begins).ShouldBe(1);
        }
        finally
        {
            begin.Set();
            write.Set();
            data.BeforeWrite = null;
            (await first.WaitAsync(guard.Token)).ShouldBeTrue();
        }
    }
}
