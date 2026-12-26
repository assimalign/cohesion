using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Transactions.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Tests for the permit of a storage's write admission: how often a running client may pass one that waits, the
/// order of the waiters, and every way a wait can end. The bounds are counted in releases, never in time: where a
/// test needs a client that watches, the gate has the patience of an hour, and a slow machine changes nothing.
/// </summary>
public class ApplyGateTests
{
    private const int turn = 6;
    private static readonly TimeSpan _deadlock = TimeSpan.FromSeconds(60);

    // No hold is long here, so only the count decides. A client that comes watches the permit only where a test says so.
    private static ApplyGate Counted(int watchers = 0) => new(watchers, patience: TimeSpan.FromHours(1), turn);

    // Every hold is long here, so every release gives the permit to the first waiter.
    private static ApplyGate Direct() => new(watchers: 0, patience: TimeSpan.Zero, turn);

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a waiter that sleeps gets the permit after a bounded number of releases")]
    public void Release_WaiterAsleep_ShouldGiveThePermitAfterItsTurn()
    {
        // Arrange: nothing ever runs for this waiter, as if its thread were not scheduled.
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();
        var waiter = new ApplyGate.Waiter();
        gate.Enqueue(waiter).ShouldBeTrue();

        // Act: one client releases and takes the permit again as long as it can.
        int passed = 0;
        for (gate.Release(); gate.TryEnter(); gate.Release()) { passed++; }

        // Assert: the waiter holds the permit now, and its release leaves the gate free.
        passed.ShouldBe(turn);
        waiter.Wake.Task.IsCompleted.ShouldBeTrue();
        gate.Withdraw(waiter).ShouldBeFalse();
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a waiter that is awake gets the permit within its turn")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_WaiterAwake_ShouldGiveThePermitWithinItsTurn(bool synchronous)
    {
        for (int round = 0; round < 50; round++)
        {
            // Arrange: the first release wakes the waiter, which then runs and watches the permit.
            var gate = Counted();
            gate.TryEnter().ShouldBeTrue();
            Task waiter = synchronous ? Task.Factory.StartNew(() => gate.Wait(Timeout.InfiniteTimeSpan, default), TaskCreationOptions.LongRunning) : gate.WaitAsync(default);
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, _deadlock).ShouldBeTrue();

            // Act: after each release the client gives the waiter all the time it needs, except for its turn.
            int passed = 0;
            for (gate.Release(); gate.TryEnter(); gate.Release())
            {
                passed++;
                SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();
            }

            // Assert
            await waiter.WaitAsync(_deadlock);
            passed.ShouldBeLessThanOrEqualTo(turn);
            gate.Release();
            gate.TryEnter().ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: the last of several waiters gets the permit after a bounded number of holds")]
    public void Release_SeveralWaiters_ShouldServeThemInOrderWithinTheBound()
    {
        // Arrange
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();
        var waiters = Enumerable.Range(0, 5).Select(_ => new ApplyGate.Waiter()).ToArray();
        foreach (var waiter in waiters) { gate.Enqueue(waiter).ShouldBeTrue(); }
        gate.Enqueue(waiters[1]).ShouldBeTrue(); // A waiter that looked in vain keeps its place.

        // Act: one client passes whoever it can. Each waiter that gets the permit releases it at once.
        var served = new List<int>();
        int holds = 0;
        while (served.Count < waiters.Length)
        {
            gate.Release();
            holds++;
            if (gate.TryEnter()) { continue; }
            served.Add(Array.FindIndex(waiters, waiter => waiter.Node.List is null && !served.Contains(Array.IndexOf(waiters, waiter))));
        }

        // Assert
        served.ShouldBe([0, 1, 2, 3, 4]);
        holds.ShouldBe(waiters.Length * (turn + 1));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a checkpoint gets its turn after a bounded number of writers")]
    public async Task TryCheckpoint_WritersComeWithoutPause_ShouldRunWithinTheBound()
    {
        for (int round = 0; round < 20; round++)
        {
            // Arrange: a writer holds the admission while the checkpoint queues.
            using var storage = new UndoTestStorage();
            var interlock = TransactionCheckpointInterlock.ForStorage(storage);
            bool completed = false;
            var writer = interlock.Enter("Writer");
            var checkpoint = Task.Factory.StartNew(() => { interlock.TryCheckpoint(Timeout.InfiniteTimeSpan); Volatile.Write(ref completed, true); }, TaskCreationOptions.LongRunning);
            SpinWait.SpinUntil(() => interlock.WaitingCount == 1, _deadlock).ShouldBeTrue();

            // Act: writers come one after the other and leave no gap for it.
            int writers = 0;
            for (writer.Dispose(); interlock.WaitingCount == 1; writer.Dispose())
            {
                writer = interlock.Enter("Writer");
                writers++;
            }

            // Assert: the last one that entered may have entered after the checkpoint.
            await checkpoint.WaitAsync(_deadlock);
            completed.ShouldBeTrue();
            writers.ShouldBeLessThanOrEqualTo(turn + 1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a long hold gives the permit to the first waiter at once")]
    public void Release_LongHold_ShouldGiveThePermitToTheFirstWaiter()
    {
        // Arrange
        var gate = Direct();
        gate.TryEnter().ShouldBeTrue();
        var waiters = Enumerable.Range(0, 3).Select(_ => new ApplyGate.Waiter()).ToArray();
        foreach (var waiter in waiters) { gate.Enqueue(waiter).ShouldBeTrue(); }

        // Act / Assert: nobody passes.
        foreach (var waiter in waiters)
        {
            gate.Release();
            gate.TryEnter().ShouldBeFalse();
            waiter.Wake.Task.IsCompleted.ShouldBeTrue();
            gate.Arrive(waiter, ApplyGate.Endless, default).ShouldBeTrue();
            gate.Withdraw(waiter).ShouldBeFalse();
        }
        gate.WaitingCount.ShouldBe(0);
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a client that comes while the permit's new owner still sleeps queues at once")]
    public async Task WaitAsync_OwnerHasNotRunYet_ShouldQueueWithoutWatching()
    {
        // Arrange: the waiter owns the permit and nothing runs for it, as if every thread were in use.
        var gate = Counted(watchers: 1);
        gate.TryEnter().ShouldBeTrue();
        var owner = new ApplyGate.Waiter();
        gate.Enqueue(owner).ShouldBeTrue();
        for (gate.Release(); gate.TryEnter(); gate.Release()) { }

        // Act: a client that watched the permit would keep its thread for an hour.
        var waits = await ComeAsync(gate).WaitAsync(_deadlock);

        // Assert
        waits.IsCompleted.ShouldBeFalse();
        gate.WatchingCount.ShouldBe(0);
        gate.Withdraw(owner).ShouldBeFalse();
        gate.Release();
        await waits.WaitAsync(_deadlock);
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
        var later = ComeAsync(gate);
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();
        gate.Release();
        (await later.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: clients that come watch the permit again once its new owner runs")]
    public async Task WaitAsync_OwnerRunsAgain_ShouldWatch()
    {
        // Arrange: every release gives the permit to the first waiter. It goes to a client for which nothing runs, so
        // the one that watches leaves its thread and queues. The next release gives the permit to that one, and it runs.
        var gate = new ApplyGate(watchers: 1, patience: TimeSpan.FromHours(1), turn: 0);
        gate.TryEnter().ShouldBeTrue();
        var watches = ComeAsync(gate);
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();
        gate.Enqueue(new ApplyGate.Waiter()).ShouldBeTrue();
        gate.Release();
        var queues = await watches.WaitAsync(_deadlock);
        queues.IsCompleted.ShouldBeFalse();
        gate.Release();
        await queues.WaitAsync(_deadlock);

        // Act
        var later = ComeAsync(gate);

        // Assert
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();
        gate.Release();
        (await later.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a client that queues takes a permit that was freed since it looked")]
    public void Enqueue_PermitWasFreedMeanwhile_ShouldTakeIt()
    {
        // Arrange: the release saw nobody in the line, so no release would ever wake this client.
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();
        gate.TryEnter().ShouldBeFalse();
        gate.Release();

        // Act
        bool queued = gate.Enqueue(new ApplyGate.Waiter());

        // Assert
        queued.ShouldBeFalse();
        gate.IsHeld.ShouldBeTrue();
        gate.WaitingCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a client that watches gives up its thread when a sleeping waiter gets the permit")]
    public async Task Release_GivenToASleepingWaiter_ShouldEndTheWatch()
    {
        // Arrange: the next release gives the permit to the waiter, for which nothing runs.
        var gate = Counted(watchers: 1);
        gate.TryEnter().ShouldBeTrue();
        var owner = new ApplyGate.Waiter();
        gate.Enqueue(owner).ShouldBeTrue();
        for (int i = 0; i < turn; i++)
        {
            gate.Release();
            gate.TryEnter().ShouldBeTrue();
        }

        var makesWay = await ComeAsync(gate).WaitAsync(_deadlock);
        var watches = ComeAsync(gate);
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();

        // Act
        gate.Release();

        // Assert
        var queues = await watches.WaitAsync(_deadlock);
        queues.IsCompleted.ShouldBeFalse();
        gate.WaitingCount.ShouldBe(2);
        gate.Withdraw(owner).ShouldBeFalse();
        gate.Release();
        await makesWay.WaitAsync(_deadlock);
        gate.Release();
        await queues.WaitAsync(_deadlock);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: the first waiter is woken halfway to its turn")]
    public async Task Release_HalfwayToTheTurn_ShouldWakeTheFirstWaiter()
    {
        // Arrange: a client always watches the permit, so no release has to wake the waiter for want of anybody else.
        var gate = Counted(watchers: 1);
        gate.TryEnter().ShouldBeTrue();
        var waiter = new ApplyGate.Waiter();
        gate.Enqueue(waiter).ShouldBeTrue();

        for (int passed = 1; passed <= (turn / 2) + 1; passed++)
        {
            waiter.Wake.Task.IsCompleted.ShouldBeFalse();
            var next = ComeAsync(gate);
            SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();

            // Act
            gate.Release();
            (await next.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        }

        // Assert
        waiter.Wake.Task.IsCompleted.ShouldBeTrue();
        gate.WaitingCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: one client that comes gives its thread to a waiter that was woken")]
    public async Task WaitAsync_WaiterWokenAndNotArrived_ShouldLetOneClientQueue()
    {
        // Arrange: the release wakes the waiter, and a running client takes the permit before it.
        var gate = Counted(watchers: 1);
        gate.TryEnter().ShouldBeTrue();
        var woken = new ApplyGate.Waiter();
        gate.Enqueue(woken).ShouldBeTrue();
        gate.Release();
        woken.Wake.Task.IsCompleted.ShouldBeTrue();
        gate.TryEnter().ShouldBeTrue();

        // Act
        var first = await ComeAsync(gate).WaitAsync(_deadlock);
        var second = ComeAsync(gate);

        // Assert: the first one queues, the second one watches and takes the permit at the release.
        first.IsCompleted.ShouldBeFalse();
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();
        gate.Release();
        (await second.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        gate.TryEnter().ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: nobody makes way for a waiter that runs already")]
    public async Task WaitAsync_WaiterArrived_ShouldLetTheClientWatch()
    {
        // Arrange
        var gate = Counted(watchers: 2);
        gate.TryEnter().ShouldBeTrue();
        var woken = new ApplyGate.Waiter();
        gate.Enqueue(woken).ShouldBeTrue();
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
        var arrives = Task.Factory.StartNew(() => gate.Arrive(woken, ApplyGate.Endless, default), TaskCreationOptions.LongRunning);
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();

        // Act
        var comes = ComeAsync(gate);

        // Assert
        SpinWait.SpinUntil(() => gate.WatchingCount == 2, _deadlock).ShouldBeTrue();
        gate.Release();
        (await Task.WhenAny(arrives, comes).WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        gate.Release();
        await Task.WhenAll(arrives, comes).WaitAsync(_deadlock);
        gate.WaitingCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: only so many clients watch the permit")]
    public async Task WaitAsync_OthersWatchAlready_ShouldQueue()
    {
        // Arrange
        var gate = Counted(watchers: 1);
        gate.TryEnter().ShouldBeTrue();
        var watches = ComeAsync(gate);
        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();

        // Act
        var queues = await ComeAsync(gate).WaitAsync(_deadlock);

        // Assert
        queues.IsCompleted.ShouldBeFalse();
        gate.WaitingCount.ShouldBe(1);
        gate.Release();
        (await watches.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        gate.Release();
        await queues.WaitAsync(_deadlock);
    }

    // A thread of its own: a client that watches the permit does not return to its caller.
    private static Task<Task> ComeAsync(ApplyGate gate)
        => Task.Factory.StartNew(() => gate.WaitAsync(default), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: the first waiter gets the permit once the holds that passed it took longer than the patience")]
    public void Release_PatienceIsOver_ShouldGiveThePermitToTheFirstWaiter()
    {
        // Arrange: a gate whose count never decides.
        var patience = TimeSpan.FromMilliseconds(5);
        var gate = new ApplyGate(watchers: 0, patience, turn: int.MaxValue);
        gate.TryEnter().ShouldBeTrue();
        var waiter = new ApplyGate.Waiter();
        gate.Enqueue(waiter).ShouldBeTrue();

        // Act: many short holds, each of which is far shorter than the patience.
        long started = Stopwatch.GetTimestamp();
        for (gate.Release(); gate.TryEnter(); gate.Release())
        {
            Stopwatch.GetElapsedTime(started).ShouldBeLessThan(_deadlock);
        }

        // Assert
        Stopwatch.GetElapsedTime(started).ShouldBeGreaterThan(patience / 2);
        gate.Withdraw(waiter).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a canceled wait does not go on with the thread that canceled it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitAsync_Canceled_ShouldNotRunTheCallerOnTheCancelingThread(bool given)
    {
        // Arrange: whoever waits for the client runs as soon as its wait ends, on the thread that ends it.
        var gate = given ? Direct() : Counted();
        gate.TryEnter().ShouldBeTrue();
        using var cancellation = new CancellationTokenSource();
        int canceler = 0, client = 0;
        var waits = gate.WaitAsync(cancellation.Token);
        var goesOn = waits.ContinueWith(_ => client = Environment.CurrentManagedThreadId, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // Act: the thread that takes a storage offline cancels while it may hold the permit and locks of the storage.
        await Task.Factory.StartNew(() =>
        {
            canceler = Environment.CurrentManagedThreadId;
            if (given) { gate.Release(); }
            cancellation.Cancel();
        }, TaskCreationOptions.LongRunning).WaitAsync(_deadlock);

        // Assert
        await goesOn.WaitAsync(_deadlock);
        client.ShouldNotBe(canceler);
        waits.IsCanceled.ShouldBe(!given);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: an interrupted thread leaves the line and gives back a permit that it got")]
    [InlineData(false)]
    [InlineData(true)]
    public void Wait_ThreadInterrupted_ShouldNotKeepThePermit(bool given)
    {
        for (int round = 0; round < 50; round++)
        {
            // Arrange
            var gate = given ? Direct() : Counted();
            gate.TryEnter().ShouldBeTrue();
            bool interrupted = false;
            var client = new Thread(() =>
            {
                try
                {
                    gate.Wait(Timeout.InfiniteTimeSpan, default);
                    gate.Release();
                    Thread.Sleep(Timeout.Infinite);
                }
                catch (ThreadInterruptedException) { interrupted = true; }
            });
            client.Start();
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, _deadlock).ShouldBeTrue();

            // Act: the interruption meets the client asleep in the line, or with the permit just given to it.
            if (given) { gate.Release(); }
            client.Interrupt();
            client.Join(_deadlock).ShouldBeTrue();

            // Assert: a waiter that stayed in the line would get the permit and never release it.
            interrupted.ShouldBeTrue();
            if (!given) { gate.Release(); }
            gate.WaitingCount.ShouldBe(0);
            gate.TryEnter().ShouldBeTrue();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a permit that was given before an exception is kept only by a canceled wait")]
    [InlineData(false)]
    [InlineData(true)]
    public void GivesUp_PermitWasGiven_ShouldReleaseItUnlessCanceled(bool canceled)
    {
        // Arrange
        var gate = Direct();
        gate.TryEnter().ShouldBeTrue();
        var waiter = new ApplyGate.Waiter();
        gate.Enqueue(waiter).ShouldBeTrue();
        gate.Release();

        // Act
        bool gaveUp = gate.GivesUp(waiter, canceled ? new OperationCanceledException() : new ThreadInterruptedException());

        // Assert
        gaveUp.ShouldBe(!canceled);
        gate.IsHeld.ShouldBe(canceled);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a wait with an end does not watch the permit past it")]
    public async Task Wait_TimedOutWhileWatching_ShouldReturnFalse()
    {
        // Arrange: without an end the client would watch for an hour.
        var gate = Counted(watchers: 1);
        gate.TryEnter().ShouldBeTrue();

        // Act
        var waits = Task.Factory.StartNew(() => gate.Wait(TimeSpan.FromMilliseconds(5), default), TaskCreationOptions.LongRunning);

        // Assert
        (await waits.WaitAsync(_deadlock)).ShouldBeFalse();
        gate.WaitingCount.ShouldBe(0);
        gate.WatchingCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a wait of no time looks once and does not queue")]
    public void Wait_NoTime_ShouldReturnAtOnce()
    {
        // Arrange
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();
        gate.Wait(TimeSpan.Zero, default).ShouldBeFalse();
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        bool entered = gate.Wait(TimeSpan.Zero, default);

        // Assert: a client that queues allocates its waiter.
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        entered.ShouldBeFalse();
        allocated.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a wake-up in vain does not start the timeout again")]
    public async Task Wait_WokenInVain_ShouldKeepItsEnd()
    {
        long started = Stopwatch.GetTimestamp();
        for (bool entered = true; entered;)
        {
            Stopwatch.GetElapsedTime(started).ShouldBeLessThan(_deadlock);

            // Arrange: no number of releases gives this waiter the permit.
            var gate = new ApplyGate(watchers: 0, patience: TimeSpan.FromHours(1), turn: int.MaxValue);
            gate.TryEnter().ShouldBeTrue();
            var waits = Task.Factory.StartNew(() => gate.Wait(TimeSpan.FromMilliseconds(20), default), TaskCreationOptions.LongRunning);

            // Act: each time the client sleeps, a release wakes it and the permit is taken before it runs.
            while (!waits.IsCompleted)
            {
                Stopwatch.GetElapsedTime(started).ShouldBeLessThan(_deadlock);
                if (gate.WaitingCount == 0 || gate.WatchingCount != 0) { continue; }
                gate.Release();
                if (!gate.TryEnter()) { break; }
            }

            // Assert: a client that was faster than the test and got the permit says nothing about its end.
            entered = await waits;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: nobody watches the permit after a long hold")]
    public async Task WaitAsync_AfterALongHold_ShouldQueueWithoutWatching()
    {
        // Arrange
        var patience = TimeSpan.FromMilliseconds(50);
        var gate = new ApplyGate(watchers: 1, patience, turn);
        gate.TryEnter().ShouldBeTrue();
        Thread.Sleep(patience * 2);
        gate.Release();
        gate.TryEnter().ShouldBeTrue();

        // Act
        var comes = ComeAsync(gate);
        int watching = 0;
        while (!comes.IsCompleted) { watching = Math.Max(watching, gate.WatchingCount); }

        // Assert
        watching.ShouldBe(0);
        gate.WaitingCount.ShouldBe(1);
        gate.Release();
        await (await comes).WaitAsync(_deadlock);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: the gate of a storage lets no more than six clients pass a waiter")]
    public void Release_GateOfAStorage_ShouldHaveTheLimitOfTheDesign()
    {
        // Arrange
        var gate = new ApplyGate();
        gate.TryEnter().ShouldBeTrue();
        gate.Enqueue(new ApplyGate.Waiter()).ShouldBeTrue();
        int passed = 0;

        // Act
        for (gate.Release(); gate.TryEnter(); gate.Release()) { passed++; }

        // Assert
        passed.ShouldBeLessThanOrEqualTo(6);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a release and a client that queues at the same moment never miss each other")]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Wait_OneReleaseAndOneClientAtTheSameMoment_ShouldAlwaysEnter(int watchers)
    {
        // Arrange: nobody else comes, so nothing would repair a wake-up that is lost.
        for (int round = 0; round < 20_000; round++)
        {
            var gate = new ApplyGate(watchers, TimeSpan.FromMicroseconds(watchers), turn);
            gate.TryEnter().ShouldBeTrue();
            using var together = new Barrier(2);

            // Act
            var client = Task.Run(async () => { together.SignalAndWait(); await gate.WaitAsync(default); });
            together.SignalAndWait();
            Thread.SpinWait(round % 40);
            gate.Release();

            // Assert
            await client.WaitAsync(_deadlock);
            gate.TryEnter().ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a waiter that gives up after its wake-up passes it on")]
    public void Withdraw_AfterTheWakeUp_ShouldWakeTheNextWaiter()
    {
        // Arrange: the release frees the permit and wakes only the first waiter.
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();
        ApplyGate.Waiter first = new(), second = new();
        gate.Enqueue(first).ShouldBeTrue();
        gate.Enqueue(second).ShouldBeTrue();
        gate.Release();
        first.Wake.Task.IsCompleted.ShouldBeTrue();
        second.Wake.Task.IsCompleted.ShouldBeFalse();

        // Act
        gate.Withdraw(first).ShouldBeTrue();

        // Assert: without that the free permit would have nobody to take it.
        second.Wake.Task.IsCompleted.ShouldBeTrue();
        gate.Arrive(second, ApplyGate.Endless, default).ShouldBeTrue();
        gate.WaitingCount.ShouldBe(0);
        gate.TryEnter().ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a waiter that gives up while the permit is held leaves the line")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Withdraw_WhileHeld_ShouldLeaveTheOthersInOrder(int leaving)
    {
        // Arrange
        var gate = Direct();
        gate.TryEnter().ShouldBeTrue();
        var waiters = Enumerable.Range(0, 3).Select(_ => new ApplyGate.Waiter()).ToList();
        foreach (var waiter in waiters) { gate.Enqueue(waiter).ShouldBeTrue(); }

        // Act
        gate.Withdraw(waiters[leaving]).ShouldBeTrue();
        waiters.RemoveAt(leaving);

        // Assert: a wake-up now would find the permit held.
        gate.WaitingCount.ShouldBe(2);
        waiters.ShouldAllBe(waiter => !waiter.Wake.Task.IsCompleted);
        foreach (var waiter in waiters)
        {
            gate.Release();
            gate.Withdraw(waiter).ShouldBeFalse();
        }
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a canceled wait throws and leaves the permit to the others")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wait_CanceledInTheLine_ShouldThrowAndLeave(bool synchronous)
    {
        // Arrange
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();
        using var cancellation = new CancellationTokenSource();
        Task canceled = synchronous
            ? Task.Factory.StartNew(() => gate.Wait(Timeout.InfiniteTimeSpan, cancellation.Token), TaskCreationOptions.LongRunning)
            : gate.WaitAsync(cancellation.Token);
        SpinWait.SpinUntil(() => gate.WaitingCount == 1, _deadlock).ShouldBeTrue();
        var other = gate.WaitAsync(default);

        // Act
        cancellation.Cancel();
        var exception = await Should.ThrowAsync<OperationCanceledException>(() => canceled.WaitAsync(_deadlock));

        // Assert
        exception.CancellationToken.ShouldBe(cancellation.Token);
        gate.WaitingCount.ShouldBe(1);
        gate.Release();
        await other.WaitAsync(_deadlock);
        gate.TryEnter().ShouldBeFalse();
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a wait that is canceled while the client watches the permit throws at once")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wait_CanceledWhileWatching_ShouldThrowAndLeave(bool queuedBefore)
    {
        // Arrange: a client that just came, or a waiter that was woken and found the permit taken, watches for an hour.
        var gate = Counted(watchers: queuedBefore ? 0 : 1);
        gate.TryEnter().ShouldBeTrue();
        using var cancellation = new CancellationTokenSource();
        var waits = Task.Factory.StartNew(() => gate.Wait(Timeout.InfiniteTimeSpan, cancellation.Token), TaskCreationOptions.LongRunning);
        if (queuedBefore)
        {
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, _deadlock).ShouldBeTrue();
            gate.Release();
            if (!gate.TryEnter())
            {
                // The waiter was faster than this thread: it holds the permit, and there is nothing to cancel.
                (await waits.WaitAsync(_deadlock)).ShouldBeTrue();
                return;
            }
        }

        SpinWait.SpinUntil(() => gate.WatchingCount == 1, _deadlock).ShouldBeTrue();

        // Act
        cancellation.Cancel();

        // Assert
        await Should.ThrowAsync<OperationCanceledException>(() => waits.WaitAsync(_deadlock));
        gate.WaitingCount.ShouldBe(0);
        gate.Release();
        gate.TryEnter().ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a permit that was given before the cancellation is kept")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wait_CanceledAfterThePermitWasGiven_ShouldHoldIt(bool synchronous)
    {
        for (int round = 0; round < 200; round++)
        {
            // Arrange
            var gate = Direct();
            gate.TryEnter().ShouldBeTrue();
            using var cancellation = new CancellationTokenSource();
            Task waiting = synchronous
                ? Task.Factory.StartNew(() => gate.Wait(Timeout.InfiniteTimeSpan, cancellation.Token), TaskCreationOptions.LongRunning)
                : gate.WaitAsync(cancellation.Token);
            SpinWait.SpinUntil(() => gate.WaitingCount == 1, _deadlock).ShouldBeTrue();

            // Act: the waiter owns the permit from here on, whether or not it knows.
            gate.Release();
            cancellation.Cancel();

            // Assert: SemaphoreSlim keeps the permit too. A caller that threw would have to give it back.
            await waiting.WaitAsync(_deadlock);
            gate.TryEnter().ShouldBeFalse();
            gate.Release();
            gate.TryEnter().ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a canceled token is refused although the permit is free")]
    public async Task Wait_CanceledBefore_ShouldNotEnter()
    {
        // Arrange
        var gate = Counted();
        var canceled = new CancellationToken(canceled: true);

        // Act / Assert
        await Should.ThrowAsync<OperationCanceledException>(() => gate.WaitAsync(canceled));
        Should.Throw<OperationCanceledException>(() => gate.Wait(TimeSpan.Zero, canceled));
        gate.TryEnter().ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: a wait that times out leaves the line")]
    public void Wait_TimedOut_ShouldReturnFalseAndLeave()
    {
        // Arrange
        var gate = Counted();
        gate.TryEnter().ShouldBeTrue();

        // Act / Assert
        gate.Wait(TimeSpan.Zero, default).ShouldBeFalse();
        gate.Wait(TimeSpan.FromMilliseconds(5), default).ShouldBeFalse();
        gate.WaitingCount.ShouldBe(0);
        gate.Release();
        gate.Wait(TimeSpan.Zero, default).ShouldBeTrue();
        gate.TryEnter().ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Gate: an invalid timeout is refused before anything else")]
    public void Wait_InvalidTimeout_ShouldThrow()
    {
        // Arrange
        var gate = Counted();

        // Act / Assert
        Should.Throw<ArgumentOutOfRangeException>(() => gate.Wait(TimeSpan.FromMilliseconds(-2), default));
        Should.Throw<ArgumentOutOfRangeException>(() => gate.Wait(TimeSpan.FromMilliseconds(int.MaxValue + 1d), default));
        gate.TryEnter().ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Gate: one holder at a time and no permit is lost, whatever ends the waits")]
    [InlineData(0, 0, 6)]
    [InlineData(0, 200, 6)]
    [InlineData(2, 200, 6)]
    [InlineData(2, 200, 0)]
    [InlineData(1, 5, 1)]
    public async Task Wait_ManyClientsWithCancellationAndTimeouts_ShouldHoldOneAtATime(int watchers, int microseconds, int passes)
    {
        // Arrange
        var gate = new ApplyGate(watchers, TimeSpan.FromMicroseconds(microseconds), passes);
        int inside = 0, overlaps = 0;
        long entered = 0, gaveUp = 0;

        async Task ClientAsync(int client)
        {
            var random = new Random(client * 7919 + watchers + microseconds);
            for (int i = 0; i < 4_000; i++)
            {
                using var cancellation = new CancellationTokenSource();
                int kind = random.Next(8);
                bool holds;
                try
                {
                    if (kind is 0 or 2) { cancellation.CancelAfter(random.Next(3)); }
                    if (kind == 1) { holds = gate.Wait(TimeSpan.FromMilliseconds(random.Next(3)), default); }
                    else if (kind == 2) { holds = gate.Wait(Timeout.InfiniteTimeSpan, cancellation.Token); }
                    else if (kind == 3) { holds = gate.TryEnter(); }
                    else { await gate.WaitAsync(cancellation.Token); holds = true; }
                }
                catch (OperationCanceledException) { holds = false; }
                if (!holds) { Interlocked.Increment(ref gaveUp); continue; }
                if (Interlocked.Increment(ref inside) != 1) { Interlocked.Increment(ref overlaps); }
                Thread.SpinWait(random.Next(kind == 4 ? 2_000 : 60));
                if (kind == 5) { await Task.Yield(); }
                Interlocked.Decrement(ref inside);
                gate.Release();
                Interlocked.Increment(ref entered);
            }
        }

        // Act: more clients than cores, so that some are always asleep.
        int clients = Environment.ProcessorCount * 2;
        await Task.WhenAll(Enumerable.Range(0, clients).Select(client => Task.Run(() => ClientAsync(client)))).WaitAsync(_deadlock);

        // Assert
        overlaps.ShouldBe(0);
        gate.WaitingCount.ShouldBe(0);
        gate.WatchingCount.ShouldBe(0);
        gaveUp.ShouldBeGreaterThan(0);
        (entered + gaveUp).ShouldBe(clients * 4_000);
        gate.TryEnter().ShouldBeTrue();
        gate.TryEnter().ShouldBeFalse();
    }
}
