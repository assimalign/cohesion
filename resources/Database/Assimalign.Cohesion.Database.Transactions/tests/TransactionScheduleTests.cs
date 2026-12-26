using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Begins, reads, writes, ends, purges and disposes from several threads at once on random
/// schedules, and checks what every engine relies on: a snapshot sees each committed writer whole or
/// not at all, the purge never removes a version an open snapshot can see, a snapshot captured after
/// a lock grant sees the commit that released the lock, and a transaction ends exactly once.
/// </summary>
[Collection(nameof(TransactionEventSourceCollection))]
public class TransactionScheduleTests
{
    private const int threads = 6;
    private static readonly TimeSpan _ceiling = TimeSpan.FromMinutes(1);

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Schedule: readers, writers, pins and purges on random schedules keep every snapshot whole and end each transaction once")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task BeginAndEnd_RandomSchedule_ShouldKeepSnapshotsWholeAndEndOnceAsync(int seed)
    {
        // Arrange
        long current = TransactionEventSource.Log.CurrentTransactions;
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        using var ceiling = new CancellationTokenSource(_ceiling);
        var tally = new Tally();

        // Act
        await RunThreadsAsync(thread => RunScheduleAsync(table, new Random((seed * 1_000) + thread), tally, 300, ceiling.Token), ceiling);

        // Assert: each kind of step ran, and nothing is left of any transaction.
        tally.Reads.ShouldBeGreaterThan(0);
        tally.Transfers.ShouldBeGreaterThan(0);
        tally.Undone.ShouldBeGreaterThan(0);
        tally.Contested.ShouldBeGreaterThan(0);
        TransactionEventSource.Log.CurrentTransactions.ShouldBe(current);
        await ShouldBeIdleAsync(table);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Schedule: disposal during begins and ends aborts or awaits each transaction and leaves none open")]
    public async Task DisposeAsync_DuringBeginsAndEnds_ShouldLeaveNoTransactionActiveAsync()
    {
        long current = TransactionEventSource.Log.CurrentTransactions;
        int refused = 0;
        int aborted = 0;

        for (int round = 0; round < 60; round++)
        {
            // Arrange
            using var table = new AccountTable();
            var coordinator = table.Coordinator;
            using var ceiling = new CancellationTokenSource(_ceiling);
            var begun = new ConcurrentBag<TransactionContext>();
            int seed = round;
            int started = 0;

            // Act: the last thread disposes while the others begin and end.
            await RunThreadsAsync(async thread =>
            {
                var random = new Random((seed * 100) + thread);
                if (thread == threads - 1)
                {
                    SpinWait.SpinUntil(() => Volatile.Read(ref started) >= 20 + (seed * 3), _ceiling).ShouldBeTrue();
                    await coordinator.DisposeAsync();
                    foreach (var context in begun) { context.State.ShouldNotBe(TransactionState.Active); }
                    return;
                }

                while (true)
                {
                    TransactionContext context;
                    try
                    {
                        context = random.Next(3) == 0
                            ? await coordinator.BeginSnapshotPinAsync(ceiling.Token)
                            : await coordinator.BeginAsync(random.Next(2) == 0 ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted, ceiling.Token);
                    }
                    catch (ObjectDisposedException)
                    {
                        Interlocked.Increment(ref refused);
                        return;
                    }

                    Interlocked.Increment(ref started);
                    begun.Add(context);
                    bool commit = random.Next(2) == 0;
                    try
                    {
                        if (!context.IsSnapshotPin && random.Next(4) == 0)
                        {
                            int from = random.Next(AccountTable.Accounts / 2);
                            await table.TryTransferAsync(context, from, from + (AccountTable.Accounts / 2), 1, ceiling.Token);
                        }

                        await EndAsync(coordinator, context, commit);
                        context.State.ShouldBe(commit ? TransactionState.Committed : TransactionState.RolledBack);
                    }
                    catch (Exception exception) when (exception is ObjectDisposedException or TransactionAbortedException)
                    {
                        Interlocked.Increment(ref aborted);
                        if (context.State == TransactionState.Active)
                        {
                            // A transfer the disposal refused: this thread still owns the transaction, and
                            // the disposal ends it.
                            SpinWait.SpinUntil(() => context.State != TransactionState.Active, _ceiling).ShouldBeTrue();
                        }
                    }
                }
            }, ceiling);

            // Assert
            foreach (var context in begun) { context.State.ShouldNotBe(TransactionState.Active); }
            ShouldHaveNoneActive(coordinator);
            TransactionEventSource.Log.CurrentTransactions.ShouldBe(current);
        }

        refused.ShouldBe(60 * (threads - 1));
        aborted.ShouldBeGreaterThan(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Schedule: a lock granted while its reader ends is released by the end or given back by the caller")]
    public async Task TryAcquire_WhileReaderEnds_ShouldLeaveNoGrantBehindAsync()
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var locks = coordinator.LockManager;
        var resource = LockResource.Entry(99, 1);
        const int rounds = 20_000;
        var readers = new TransactionContext[rounds];
        for (int round = 0; round < rounds; round++)
        {
            readers[round] = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        }
        using var barrier = new Barrier(2);
        int grantedRound = -1;
        int endedRound = -1;
        int grantedAfterEnd = 0;

        // Act: one thread asks for the lock as an engine does, the other ends the reader. In a quarter
        // of the rounds the end comes first, in another the grant does, and in the rest they race.
        var ending = Task.Factory.StartNew(() =>
        {
            for (int round = 0; round < rounds; round++)
            {
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                if (round % 4 == 1) { SpinWait.SpinUntil(() => Volatile.Read(ref grantedRound) == round, _ceiling).ShouldBeTrue(); }
                coordinator.CommitAsync(readers[round], CancellationToken.None).AsTask().GetAwaiter().GetResult();
                Volatile.Write(ref endedRound, round);
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();
            }
        }, TaskCreationOptions.LongRunning);

        for (int round = 0; round < rounds; round++)
        {
            var reader = readers[round];
            barrier.SignalAndWait(_ceiling).ShouldBeTrue();
            if (round % 4 == 0) { SpinWait.SpinUntil(() => Volatile.Read(ref endedRound) == round, _ceiling).ShouldBeTrue(); }
            else { Thread.SpinWait(round % 64); }
            locks.TryAcquire(reader.Sequence, resource, LockMode.Exclusive).ShouldBeTrue();
            bool ended = reader.State != TransactionState.Active;
            Volatile.Write(ref grantedRound, round);
            if (ended)
            {
                grantedAfterEnd++;
                locks.ReleaseAll(reader.Sequence);
            }
            barrier.SignalAndWait(_ceiling).ShouldBeTrue();

            // Assert
            locks.MayOwn(reader.Sequence).ShouldBeFalse();
        }

        await ending;
        grantedAfterEnd.ShouldBeGreaterThanOrEqualTo(rounds / 4);
        grantedAfterEnd.ShouldBeLessThanOrEqualTo(rounds - (rounds / 4));
    }

    private static async Task RunScheduleAsync(AccountTable table, Random random, Tally tally, int steps, CancellationToken cancellationToken)
    {
        var coordinator = table.Coordinator;
        for (int step = 0; step < steps; step++)
        {
            int kind = random.Next(100);
            if (kind < 30)
            {
                // A fixed snapshot reads the same total for as long as it is open.
                var reader = await coordinator.BeginAsync(random.Next(2) == 0 ? IsolationLevel.Snapshot : IsolationLevel.Serializable, cancellationToken);
                for (int read = random.Next(1, 4); read > 0; read--)
                {
                    table.ReadTotal(reader.Snapshot).ShouldBe(AccountTable.Total);
                    Thread.SpinWait(random.Next(2_000));
                }

                await EndAsync(coordinator, reader, random.Next(2) == 0);
                Interlocked.Increment(ref tally.Reads);
            }
            else if (kind < 55)
            {
                // Read-committed statements, each under a pin begun before its snapshot is captured.
                var reader = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, cancellationToken);
                for (int statement = random.Next(1, 4); statement > 0; statement--)
                {
                    var pin = await coordinator.BeginSnapshotPinAsync(cancellationToken);
                    var view = reader.PinStatementSnapshot();
                    table.ReadTotal(view.Snapshot).ShouldBe(AccountTable.Total);
                    Thread.SpinWait(random.Next(500));
                    table.ReadTotal(view.Snapshot).ShouldBe(AccountTable.Total);
                    await EndAsync(coordinator, pin, random.Next(2) == 0);
                }

                await EndAsync(coordinator, reader, random.Next(2) == 0);
                Interlocked.Increment(ref tally.Reads);
            }
            else if (kind < 88)
            {
                await TransferAsync(table, random, tally, cancellationToken);
            }
            else if (kind < 94)
            {
                coordinator.RunVersionPurgePass(cancellationToken);
            }
            else
            {
                await ContestEndAsync(table, random, cancellationToken);
                Interlocked.Increment(ref tally.Contested);
            }
        }
    }

    private static async Task TransferAsync(AccountTable table, Random random, Tally tally, CancellationToken cancellationToken)
    {
        var coordinator = table.Coordinator;
        var writer = await coordinator.BeginAsync(random.Next(3) == 0 ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted, cancellationToken);
        bool done = true;
        for (int transfer = random.Next(1, 3); transfer > 0 && done; transfer--)
        {
            int from = random.Next(AccountTable.Accounts);
            int to = (from + random.Next(1, AccountTable.Accounts)) % AccountTable.Accounts;
            done = await table.TryTransferAsync(writer, from, to, random.Next(1, 50), cancellationToken);
        }

        if (done && random.Next(4) != 0)
        {
            await coordinator.CommitAsync(writer, CancellationToken.None);
            writer.State.ShouldBe(TransactionState.Committed);
            Interlocked.Increment(ref tally.Transfers);
        }
        else
        {
            await coordinator.RollbackAsync(writer, CancellationToken.None);
            writer.State.ShouldBe(TransactionState.RolledBack);
            Interlocked.Increment(ref tally.Undone);
        }
    }

    // A commit and a rollback of one transaction at once: one ends it, the other is refused.
    private static async Task ContestEndAsync(AccountTable table, Random random, CancellationToken cancellationToken)
    {
        var coordinator = table.Coordinator;
        var context = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (random.Next(2) == 0)
        {
            int from = random.Next(AccountTable.Accounts / 2);
            await table.TryTransferAsync(context, from, from + (AccountTable.Accounts / 2), 1, cancellationToken);
        }

        var commit = Task.Run(() => TryEndAsync(coordinator, context, commit: true), CancellationToken.None);
        bool rolledBack = await TryEndAsync(coordinator, context, commit: false);
        bool committed = await commit;
        committed.ShouldNotBe(rolledBack);
        context.State.ShouldBe(committed ? TransactionState.Committed : TransactionState.RolledBack);
    }

    private static async Task<bool> TryEndAsync(TransactionCoordinator coordinator, TransactionContext context, bool commit)
    {
        try
        {
            await EndAsync(coordinator, context, commit);
            return true;
        }
        catch (TransactionAbortedException)
        {
            return false;
        }
    }

    private static ValueTask EndAsync(TransactionCoordinator coordinator, TransactionContext context, bool commit) => commit
        ? coordinator.CommitAsync(context, CancellationToken.None)
        : coordinator.RollbackAsync(context, CancellationToken.None);

    private static async Task ShouldBeIdleAsync(AccountTable table)
    {
        var coordinator = table.Coordinator;
        ShouldHaveNoneActive(coordinator);
        for (ulong owner = 0; owner < 64; owner++) { coordinator.LockManager.MayOwn(new TransactionSequence(owner)).ShouldBeFalse(); }

        coordinator.RunVersionPurgePass(CancellationToken.None);
        for (int account = 0; account < AccountTable.Accounts; account++) { table.CountVersions(account).ShouldBe(1); }

        var last = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        table.ReadTotal(last.Snapshot).ShouldBe(AccountTable.Total);
        last.Snapshot.Minimum.ShouldBe(last.Sequence);
        await coordinator.CommitAsync(last, CancellationToken.None);
    }

    private static void ShouldHaveNoneActive(TransactionCoordinator coordinator)
    {
        coordinator.GetOpenContexts().ShouldBeEmpty();

        // A snapshot's minimum is below its maximum while a writer is active.
        var snapshot = coordinator.Manager.CaptureSnapshot(TransactionSequence.None);
        snapshot.Minimum.ShouldBe(snapshot.Maximum);
        coordinator.Manager.OldestActive.ShouldBeGreaterThanOrEqualTo(snapshot.Maximum);
    }

    // Real threads, so the steps interleave wherever the scheduler puts them.
    private static async Task RunThreadsAsync(Func<int, Task> run, CancellationTokenSource stop)
    {
        var failures = new ConcurrentQueue<Exception>();
        var workers = new List<Thread>();
        using var barrier = new Barrier(threads);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = threads;
        for (int index = 0; index < threads; index++)
        {
            int thread = index;
            var worker = new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait(_ceiling);
                    run(thread).GetAwaiter().GetResult();
                }
                catch (Exception exception)
                {
                    // The other threads may wait for a lock this one holds, so the first failure stops them.
                    failures.Enqueue(exception);
                    stop.Cancel();
                }
                finally
                {
                    if (Interlocked.Decrement(ref running) == 0) { ended.SetResult(); }
                }
            })
            { IsBackground = true };
            workers.Add(worker);
            worker.Start();
        }

        await ended.Task.WaitAsync(_ceiling + _ceiling);
        foreach (var worker in workers) { worker.Join(); }
        if (failures.TryPeek(out var first)) { throw new InvalidOperationException("A thread failed.", first); }
    }

    private sealed class Tally
    {
        internal int Reads;
        internal int Transfers;
        internal int Undone;
        internal int Contested;
    }
}
