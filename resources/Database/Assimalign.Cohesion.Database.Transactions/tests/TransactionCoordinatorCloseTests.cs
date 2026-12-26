using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Covers a coordinator that closes while a writer it does not know is still at work.
/// </summary>
public sealed class TransactionCoordinatorCloseTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    [Fact(DisplayName = "Cohesion Test [Transactions] - Close: Should wait until the writer inside the gate has left")]
    public async Task DisposeAsync_WriterInsideTheGate_ShouldWaitForItAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using var leave = new ManualResetEventSlim();
        var writer = await HoldGateAsync(storage, leave);

        // Act
        var closing = coordinator.DisposeAsync().AsTask();
        bool closedUnderTheWriter = closing.IsCompleted;
        leave.Set();
        await writer.WaitAsync(_timeout);
        await closing.WaitAsync(_timeout);

        // Assert
        closedUnderTheWriter.ShouldBeFalse();
        storage.HasActiveTransactions.ShouldBeFalse();
        Should.NotThrow(() => storage.Checkpoint());
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - Close: Should refuse the writers that wait for the gate and the ones after them")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisposeAsync_WritersWaiting_ShouldRefuseThemAsync(bool asynchronous, bool waitForAdmission)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var leave = new ManualResetEventSlim();
        var writer = await HoldGateAsync(storage, leave);
        var waiting = StartWaiting(gate, asynchronous, waitForAdmission);

        // Act
        var closing = coordinator.DisposeAsync().AsTask();
        // The writer inside is still there, so only the close can have ended the wait.
        await Should.ThrowAsync<ObjectDisposedException>(waiting.WaitAsync(_timeout));
        leave.Set();
        await writer.WaitAsync(_timeout);
        await closing.WaitAsync(_timeout);

        // Assert
        await Should.ThrowAsync<ObjectDisposedException>(EnterAsync(gate, asynchronous, waitForAdmission));
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - Close: Should let an undo that waits before it finish and refuse one that comes later")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_MandatoryCleanup_ShouldRefuseItAfterTheCloseAsync(bool asynchronous)
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var leave = new ManualResetEventSlim();
        var writer = await HoldGateAsync(storage, leave);
        var before = gate.WaitAsync(drain: true).AsTask();

        // Act
        var closing = coordinator.DisposeAsync().AsTask();
        leave.Set();
        await writer.WaitAsync(_timeout);
        await before.WaitAsync(_timeout);
        bool closedUnderTheUndo = closing.IsCompleted;
        gate.Release();
        await closing.WaitAsync(_timeout);

        // Assert
        closedUnderTheUndo.ShouldBeFalse();
        await Should.ThrowAsync<ObjectDisposedException>(EnterAsync(gate, asynchronous, drain: true));
        Should.NotThrow(() => storage.Checkpoint());
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - Close: Should not wait for a gate that its own caller holds")]
    public async Task DisposeAsync_CallerHoldsTheGate_ShouldNotWaitForItselfAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);

        // Act
        await DedicatedTestTask.Run(() =>
        {
            using var held = gate.Enter("Test");
            coordinator.DisposeAsync().AsTask().Wait(_timeout).ShouldBeTrue();
        }).WaitAsync(_timeout);

        // Assert
        Should.Throw<ObjectDisposedException>(() => gate.Enter("Test"));
        Should.Throw<ObjectDisposedException>(() => gate.Enter("Test", drain: true));
    }

    [Theory(DisplayName = "Cohesion Test [Transactions] - Close: Should admit writers again when the storage gets a new coordinator")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Constructor_StorageOfAClosedCoordinator_ShouldAdmitWritersAsync(bool waitForAdmission)
    {
        // Arrange: a writer waits when the first coordinator closes, so its notice is canceled.
        using var storage = new UndoTestStorage();
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        var first = new TransactionCoordinator(storage, storage.Log, storage.Records);
        using (var leave = new ManualResetEventSlim())
        {
            var writer = await HoldGateAsync(storage, leave);
            var refused = StartWaiting(gate, asynchronous: false, waitForAdmission);
            var closing = first.DisposeAsync().AsTask();
            await Should.ThrowAsync<ObjectDisposedException>(refused.WaitAsync(_timeout));
            leave.Set();
            await writer.WaitAsync(_timeout);
            await closing.WaitAsync(_timeout);
        }

        // Act: a second disposal of the first one changes nothing.
        await using var second = new TransactionCoordinator(storage, storage.Log, storage.Records);
        await first.DisposeAsync();

        // Assert: also for a writer that has to wait, which must get a new notice.
        using var leaveAgain = new ManualResetEventSlim();
        var writerAgain = await HoldGateAsync(storage, leaveAgain);
        var waiting = StartWaiting(gate, asynchronous: false, waitForAdmission);
        leaveAgain.Set();
        await writerAgain.WaitAsync(_timeout);
        await waiting.WaitAsync(_timeout);
        var context = await second.BeginAsync(IsolationLevel.Snapshot);
        await second.ApplyStatementAsync(context, _ => 0);
        await second.CommitAsync(context);
    }

    [Fact(DisplayName = "Cohesion Test [Transactions] - Close: Should keep an offline storage closed for a new coordinator")]
    public async Task Constructor_OfflineStorage_ShouldStayClosedAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        await using (new TransactionCoordinator(storage, storage.Log, storage.Records)) { }
        storage.TakeOffline(StorageOfflineCause.CheckpointFailures, "close test", new IOException("test failure"));

        // Act
        await using var second = new TransactionCoordinator(storage, storage.Log, storage.Records);

        // Assert
        Should.Throw<StorageOfflineException>(() => gate.Enter("Test"));
    }

    private static async Task<Task> HoldGateAsync(UndoTestStorage storage, ManualResetEventSlim leave)
    {
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = DedicatedTestTask.Run(() =>
        {
            using (TransactionCheckpointInterlock.ForStorage(storage).Enter("Test"))
            using (storage.BeginTransaction())
            {
                inside.SetResult();
                leave.Wait(_timeout).ShouldBeTrue();
            }
        });
        await inside.Task.WaitAsync(_timeout);
        return writer;
    }

    private static Task StartWaiting(TransactionCheckpointInterlock gate, bool asynchronous, bool waitForAdmission)
    {
        if (asynchronous) { return EnterAsync(gate, asynchronous, waitForAdmission); }
        Thread? thread = null;
        var waiting = DedicatedTestTask.Run(() =>
        {
            Volatile.Write(ref thread, Thread.CurrentThread);
            gate.Enter("Test", waitForAdmission: waitForAdmission).Dispose();
        });
        SpinWait.SpinUntil(() => Volatile.Read(ref thread) is { } blocked
            && (blocked.ThreadState & ThreadState.WaitSleepJoin) != 0, _timeout).ShouldBeTrue();
        return waiting;
    }

    private static async Task EnterAsync(TransactionCheckpointInterlock gate, bool asynchronous, bool waitForAdmission = true, bool drain = false)
    {
        if (!asynchronous)
        {
            gate.Enter("Test", waitForAdmission: waitForAdmission, drain: drain).Dispose();
            return;
        }
        await gate.WaitAsync(waitForAdmission: waitForAdmission, drain: drain);
        gate.Release();
    }
}
