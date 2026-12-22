using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

public partial class TransactionCoordinatorRecoveryTests
{
    /// <summary>
    /// Exercise the actual holder callbacks on each exit, including the logical end paths that
    /// consume an abort failure or defer a failed undo.
    /// </summary>
    /// <param name="holder">The operation that owns the callback.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Transactions] - An independent write is refused only for the lifetime of its holder")]
    [InlineData("Raw")]
    [InlineData("Apply")]
    [InlineData("Commit")]
    [InlineData("Abort")]
    [InlineData("Undo")]
    [InlineData("PartialUndo")]
    [InlineData("Prune")]
    [InlineData("IndexPrune")]
    [InlineData("Checkpoint")]
    [InlineData("DeferredCheckpoint")]
    [InlineData("ApplyCheckpoint")]
    [InlineData("Recovery")]
    public async Task EnterIndependent_InsideHolder_ShouldRefuseBeforeMutationAndClearOnEveryExit(string holder)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await CheckHolderAsync(holder, null, deadline.Token);
        await CheckHolderAsync(holder, new InvalidOperationException("Injected holder failure."), deadline.Token);
        await CheckHolderAsync(holder, new OperationCanceledException(new CancellationToken(canceled: true)), deadline.Token);
    }

    private static async Task CheckHolderAsync(string holder, Exception? failure, CancellationToken token)
    {
        // Arrange
        using var storage = holder == "Recovery" ? OpenWithUncommittedVersion() : CoordinatorStorage.Create();
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        var records = new InterceptRecordSpace(storage.Records);
        ExecutionContext? captured = null;
        void Probe()
        {
            AssertNestedWriteRefused(storage, gate, holder, token);
            captured.ShouldBeNull();
            captured = ExecutionContext.Capture();
            if (failure is not null) { throw failure; }
        }

        await using var coordinator = new TransactionCoordinator(storage, storage.Log, records, (_, _) =>
        {
            if (holder == "IndexPrune") { Probe(); }
            return new ValueTask<long>(0);
        }) { GuardIndependentWrites = true };

        void DeferCheckpoint()
        {
            Task<bool> worker;
            using (ExecutionContext.SuppressFlow())
            {
                worker = DedicatedTestTask.Run(() => coordinator.TryCheckpoint(TimeSpan.Zero, token), token);
            }
            worker.WaitAsync(token).GetAwaiter().GetResult().ShouldBeFalse();
        }

        // Act
        Exception? observed = null;
        try
        {
            switch (holder)
            {
                case "Raw":
                    using (gate.EnterIndependent("Raw", cancellationToken: token))
                    using (var bracket = storage.BeginTransaction("Raw"))
                    {
                        Probe();
                        bracket.Commit();
                    }
                    break;
                case "Checkpoint":
                case "DeferredCheckpoint":
                case "ApplyCheckpoint":
                    coordinator.BeforeCheckpoint = _ => Probe();
                    if (holder == "Checkpoint") { coordinator.Checkpoint(token); }
                    else
                    {
                        if (holder == "ApplyCheckpoint")
                        {
                            var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
                            await coordinator.ApplyStatementAsync(transaction, _ =>
                            {
                                DeferCheckpoint();
                                return 1;
                            }, token);
                        }
                        else
                        {
                            using var lease = gate.EnterIndependent("Raw", cancellationToken: token);
                            DeferCheckpoint();
                        }
                        // Release reports a failure to the next checkpoint request.
                        if (failure is not null) { coordinator.TryCheckpoint(TimeSpan.Zero, token); }
                    }
                    break;
                case "IndexPrune":
                    coordinator.RunVersionPurgePass(token);
                    break;
                case "Recovery":
                    records.Deleting = Probe;
                    coordinator.AnalyzeAndScrub(token);
                    break;
                default:
                    await ExerciseWriterAsync(holder, storage, coordinator, records, Probe, token);
                    break;
            }
        }
        catch (Exception exception) when (failure is not null)
        {
            observed = exception;
        }
        finally
        {
            coordinator.BeforeCheckpoint = null;
            records.Deleting = null;
        }

        // Assert. Exercise both the caller and a copy of the exact context that observed the refusal.
        captured.ShouldNotBeNull();
        if (holder == "Commit" && failure is not null)
        {
            observed.ShouldBeOfType<TransactionAbortedException>().InnerException.ShouldBeSameAs(failure);
        }
        else if (holder is "Abort" or "Undo") { observed.ShouldBeNull(); }
        else if (failure is null) { observed.ShouldBeNull(); }
        else { observed.ShouldBeSameAs(failure); }
        using (gate.EnterIndependent("After", cancellationToken: token)) { }
        ExecutionContext.Run(captured!, _ =>
        {
            using var lease = gate.EnterIndependent("AfterCaptured", cancellationToken: token);
        }, null);
        if (holder == "Undo" && failure is not null) { coordinator.RunVersionPurgePass(token).ShouldBe(1); }
    }

    private static async Task ExerciseWriterAsync(string holder, CoordinatorStorage storage, TransactionCoordinator coordinator,
        InterceptRecordSpace records, Action probe, CancellationToken token)
    {
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        if (holder == "Apply")
        {
            await coordinator.ApplyStatementAsync<int>(transaction, async _ =>
            {
                AssertNestedWriteRefused(storage, TransactionCheckpointInterlock.ForStorage(storage), holder, token);
                await Task.Yield();
                Should.Throw<StorageTransactionException>(() => coordinator.AnalyzeAndScrub(token));
                probe();
                return 1;
            }, cancellationToken: token);
            return;
        }

        var savepoint = holder == "PartialUndo" ? await coordinator.CreateSavepointAsync(transaction, token) : null;
        await coordinator.ApplyStatementAsync(transaction, bracket =>
        {
            var writer = transaction.Sequence;
            if (holder == "Prune")
            {
                var row = storage.Insert(bracket, Stamped(TransactionSequence.None, writer));
                coordinator.VersionStore.RecordTombstoned(writer, row.PageId, row.SlotIndex);
            }
            else
            {
                var row = storage.Insert(bracket, Stamped(writer, TransactionSequence.None));
                coordinator.VersionStore.RecordCreated(writer, row.PageId, row.SlotIndex);
            }
            return 1;
        }, token);

        switch (holder)
        {
            case "Commit":
                coordinator.BeforeCommitRecord = _ => probe();
                await coordinator.CommitAsync(transaction, token);
                break;
            case "Abort":
                coordinator.BeforeAbortRecord = _ => probe();
                await coordinator.RollbackAsync(transaction, token);
                break;
            case "Undo":
                records.Deleting = probe;
                await coordinator.RollbackAsync(transaction, token);
                break;
            case "PartialUndo":
                records.Deleting = probe;
                await coordinator.RollbackToSavepointAsync(transaction, savepoint!, token);
                break;
            case "Prune":
                await coordinator.CommitAsync(transaction, token);
                records.Deleting = probe;
                coordinator.RunVersionPurgePass(token).ShouldBe(1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(holder));
        }
    }

    private static CoordinatorStorage OpenWithUncommittedVersion()
    {
        using var original = CoordinatorStorage.Create();
        var writer = new TransactionSequence((ulong)original.ReserveTransactionSequence());
        original.Log.AppendBegin((long)writer.Value);
        using (var bracket = original.BeginTransaction())
        {
            original.Insert(bracket, Stamped(writer, TransactionSequence.None));
            bracket.Commit();
        }
        var images = original.CaptureImages();
        return CoordinatorStorage.Open(images.Data, images.Journal);
    }

    private static void AssertNestedWriteRefused(CoordinatorStorage storage, TransactionCheckpointInterlock gate,
        string holder, CancellationToken token)
    {
        int enteringThread = Environment.CurrentManagedThreadId;
        // Apply owns its release checkpoint until EndApplyScope. A raw release clears
        // its thread identity before servicing the checkpoint and retains only the marker.
        bool applying = holder is "Apply" or "PartialUndo" or "ApplyCheckpoint";
        void Check()
        {
            long lsn = storage.Log.LastLsn;
            long bytes = storage.JournalLength;
            int dirty = storage.DirtyPageCount;
            gate.IsApplying.ShouldBe(applying);
            if (applying || (holder == "Raw" && Environment.CurrentManagedThreadId == enteringThread))
            {
                using var lease = gate.Enter("ParticipatingHelper", cancellationToken: token);
                AssertIndependentRefused();
            }
            else
            {
                AssertRecursiveWait(() =>
                {
                    using var lease = gate.Enter("ParticipatingHelper", cancellationToken: token);
                });
                AssertIndependentRefused();
            }
            Should.Throw<StorageTransactionException>(() =>
            {
                using var lease = gate.EnterIndependent("Independent", cancellationToken: token);
            });
            storage.Log.LastLsn.ShouldBe(lsn);
            storage.JournalLength.ShouldBe(bytes);
            storage.DirtyPageCount.ShouldBe(dirty);
        }

        void AssertIndependentRefused()
        {
            var refusal = Should.Throw<StorageTransactionException>(gate.ThrowIfWriteNested);
            refusal.Message.ShouldContain("independent write", Case.Sensitive);
        }

        Check();
        DedicatedTestTask.Run(async () =>
        {
            await Task.Yield();
            Environment.CurrentManagedThreadId.ShouldNotBe(enteringThread);
            Check();
        }, token).WaitAsync(token).GetAwaiter().GetResult();
    }

    private static void AssertRecursiveWait(Action attempt)
        => Should.Throw<StorageTransactionException>(attempt).Message
            .ShouldContain("cannot wait for the checkpoint interlock held by its own scope", Case.Sensitive);

    /// <summary>
    /// A child can acquire its own admission only after the raw writer releases its scope.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Transactions] - A raw writer's child cannot enter until release and then owns its apply")]
    public async Task EnterIndependent_ChildOutlivesScope_ShouldAcquireItsOwnApplyMarker()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var storage = CoordinatorStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { GuardIndependentWrites = true };
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        using var checkedWhileHeld = new ManualResetEventSlim();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act. Only the first probe must finish under the thread-affine lease.
        Task child;
        using (gate.EnterIndependent("Parent", cancellationToken: token))
        {
            child = DedicatedTestTask.Run(async () =>
            {
                try
                {
                    long lsn = storage.Log.LastLsn;
                    long length = storage.JournalLength;
                    int dirty = storage.DirtyPageCount;
                    AssertRecursiveWait(() => { using var lease = gate.Enter("Child", cancellationToken: token); });
                    Should.Throw<StorageTransactionException>(() =>
                    {
                        using var lease = gate.EnterIndependent("Child", cancellationToken: token);
                    }).Message.ShouldContain("independent write", Case.Sensitive);
                    AssertRecursiveWait(() => gate.TryCheckpoint(TimeSpan.Zero, token));
                    AssertRecursiveWait(() => coordinator.ApplyStatementAsync(transaction, _ => 1, token).GetAwaiter().GetResult());
                    storage.Log.LastLsn.ShouldBe(lsn);
                    storage.JournalLength.ShouldBe(length);
                    storage.DirtyPageCount.ShouldBe(dirty);
                }
                finally { checkedWhileHeld.Set(); }
                await released.Task.WaitAsync(token);

                // Assert. The same captured context can now acquire the gate.
                using (gate.Enter("Child", cancellationToken: token)) { }
                using (gate.EnterIndependent("Child", cancellationToken: token)) { }
                gate.TryCheckpoint(TimeSpan.Zero, token).ShouldBeTrue();
                await coordinator.ApplyStatementAsync(transaction, _ =>
                {
                    gate.IsApplying.ShouldBeTrue();
                    using var nested = gate.Enter("Helper", cancellationToken: token);
                    Should.Throw<StorageTransactionException>(gate.ThrowIfWriteNested);
                    Should.Throw<StorageTransactionException>(() => coordinator.TryCheckpoint(TimeSpan.Zero, token))
                        .Message.ShouldContain("inside a statement apply", Case.Sensitive);
                    return 1;
                }, token);
                gate.ThrowIfWriteNested();
            }, token);
            checkedWhileHeld.Wait(token);
        }
        released.SetResult();
        await child.WaitAsync(token);
        await coordinator.RollbackAsync(transaction, token);
    }

    /// <summary>
    /// A logical commit cannot admit another writer even when the physical gate is free.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Transactions] - Logical commit refuses another transaction's statement before its bracket")]
    public async Task ApplyStatementAsync_BeforeCommitRecord_ShouldRefuseRecursiveWait()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var storage = CoordinatorStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { GuardIndependentWrites = true };
        var writer = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var other = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        await coordinator.ApplyStatementAsync(writer, _ => 1, token);
        bool checkedCommit = false;
        coordinator.BeforeCommitRecord = sequence =>
        {
            sequence.ShouldBe((long)writer.Sequence.Value);
            long lsn = storage.Log.LastLsn;
            AssertRecursiveWait(() => coordinator.ApplyStatementAsync(other, _ => 1, token).GetAwaiter().GetResult());
            storage.Log.LastLsn.ShouldBe(lsn);
            checkedCommit = true;
        };

        // Act
        await coordinator.CommitAsync(writer, token);

        // Assert
        checkedCommit.ShouldBeTrue();
        await coordinator.ApplyStatementAsync(other, _ => 1, token);
        await coordinator.RollbackAsync(other, token);
    }

    /// <summary>
    /// A plain storage checkpoint has no coordinator policy to mark its callbacks.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Transactions] - An unbound checkpoint leaves the flow unmarked")]
    public void TryCheckpoint_UnboundStorage_ShouldLeaveFlowUnmarked()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        bool checkedWrite = false;
        data.BeforeWrite = () =>
        {
            gate.ThrowIfWriteNested();
            checkedWrite = true;
        };

        // Act
        try { gate.TryCheckpoint(TimeSpan.Zero, deadline.Token).ShouldBeTrue(); }
        finally { data.BeforeWrite = null; }

        // Assert
        checkedWrite.ShouldBeTrue();
    }

    /// <summary>
    /// Check the exclusive recovery checkpoint at its header write, where the coordinator's
    /// ordinary checkpoint hook does not run.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Transactions] - Recovery completion guards the header write against independent entry")]
    public async Task CompleteRecovery_HeaderWrite_ShouldRefuseIndependentEntryUntilExit()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { GuardIndependentWrites = true };
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        bool checkedHeader = false;
        data.BeforeWrite = () =>
        {
            AssertNestedWriteRefused(storage, gate, "CompleteRecovery", deadline.Token);
            checkedHeader = true;
        };

        // Act
        try { coordinator.CompleteRecovery(deadline.Token); }
        finally { data.BeforeWrite = null; }

        // Assert
        checkedHeader.ShouldBeTrue();
        using var after = gate.EnterIndependent("AfterRecovery", cancellationToken: deadline.Token);
    }

    /// <summary>
    /// A failed recovery header write revokes the marker even when storage goes offline.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Transactions] - A failed recovery header write clears ownership")]
    public async Task CompleteRecovery_HeaderWriteFailure_ShouldClearOwnership()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var data = new CheckpointDataStream();
        using var storage = CoordinatorStorage.Create(data);
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { GuardIndependentWrites = true };
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        var failure = new IOException("Recovery header write failed.");
        data.BeforeWrite = () =>
        {
            Should.Throw<StorageTransactionException>(gate.ThrowIfWriteNested);
            throw failure;
        };

        // Act
        StorageOfflineException offline;
        try { offline = Should.Throw<StorageOfflineException>(() => coordinator.CompleteRecovery(deadline.Token)); }
        finally { data.BeforeWrite = null; }

        // Assert
        offline.InnerException.ShouldBeSameAs(failure);
        gate.ThrowIfWriteNested();
    }

    /// <summary>
    /// A child or timer that outlives an apply cannot inherit the rights of the next holder.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Transactions] - Delayed task and timer contexts cannot revive write ownership")]
    public async Task ThrowIfWriteNested_DelayedCallbacksDuringAnotherApply_ShouldAllowUnrelatedFlows()
    {
        // Arrange
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var storage = CoordinatorStorage.Create();
        using var other = CoordinatorStorage.Create();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records) { GuardIndependentWrites = true };
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elapsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, token);
        var callbacks = await coordinator.ApplyStatementAsync(transaction, _ =>
        {
            using var independent = TransactionCheckpointInterlock.ForStorage(other).EnterIndependent("Other", cancellationToken: token);
            var child = Task.Run(async () =>
            {
                await start.Task.WaitAsync(token);
                gate.ThrowIfWriteNested();
            }, token);
            var timer = new Timer(_ =>
            {
                try { gate.ThrowIfWriteNested(); elapsed.SetResult(); }
                catch (Exception exception) { elapsed.SetException(exception); }
            });
            return (child, timer);
        }, token);
        using var delayedTimer = callbacks.timer;

        // Act
        await coordinator.ApplyStatementAsync<int>(transaction, async _ =>
        {
            start.SetResult();
            delayedTimer.Change(0, Timeout.Infinite);
            await Task.WhenAll(callbacks.child, elapsed.Task).WaitAsync(token);

            // Assert
            Should.Throw<StorageTransactionException>(gate.ThrowIfWriteNested);
            return 1;
        }, cancellationToken: token);
        await coordinator.RollbackAsync(transaction, token);
    }

    /// <summary>
    /// Independent writer tracking belongs to a live coordinator binding. A storage
    /// can bind another coordinator that has no independent writers.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Transactions] - Coordinator rebinding keeps independent write tracking local to the binding")]
    public async Task Checkpoint_ReboundStorage_ShouldUseTheLiveCoordinatorPolicy()
    {
        // Arrange
        using var storage = CoordinatorStorage.Create();
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        int guarded = 0, participating = 0;

        // Act
        await using (var first = new TransactionCoordinator(storage, storage.Log, storage.Records) { GuardIndependentWrites = true })
        {
            first.BeforeCheckpoint = _ =>
            {
                Should.Throw<StorageTransactionException>(gate.ThrowIfWriteNested);
                guarded++;
            };
            first.Checkpoint(deadline.Token);
        }
        await using var second = new TransactionCoordinator(storage, storage.Log, storage.Records);
        second.BeforeCheckpoint = _ =>
        {
            gate.ThrowIfWriteNested();
            participating++;
        };
        second.Checkpoint(deadline.Token);

        // Assert
        second.GuardIndependentWrites.ShouldBeFalse();
        guarded.ShouldBe(1);
        participating.ShouldBe(1);
    }
}
