using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Tests for the moment a request at the front of a lock's queue looks for its grant before it sleeps: a grant finds
/// it awake, everything that ends a wait ends it too, and the order of the grants stays the order of the queue.
/// A look lasts an hour here, so a test knows which requests look, whatever the speed of the machine.
/// </summary>
public class LockWaitLookTests
{
    private static readonly LockResource _resource = LockResource.Entry(1, 1);
    private static readonly LockResource _other = LockResource.Entry(1, 2);
    private static readonly TransactionSequence _one = new(1);
    private static readonly TransactionSequence _two = new(2);
    private static readonly TransactionSequence _three = new(3);
    private static readonly TimeSpan _deadlock = TimeSpan.FromSeconds(60);

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: a grant that comes while the request looks does not leave its thread")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireAsync_GrantedWhileLooking_ShouldCompleteOnItsThread(bool engineMode)
    {
        // Arrange
        using var looks = new LongLooks(1);
        var locks = looks.Locks;
        if (engineMode) { locks.EnterEngineMode(_ => false, () => false, "look"); }
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        var completed = looks.Request(_two, _resource);
        looks.WaitForLooking(1);

        // Act
        locks.ReleaseAll(_one);

        // Assert: a request that had slept would have returned to its caller before its grant.
        (await completed.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        locks.LookingCount.ShouldBe(0);
        locks.TryAcquire(_three, _resource, LockMode.Shared).ShouldBeFalse();
        locks.ReleaseAll(_two);
        locks.TryAcquire(_three, _resource, LockMode.Shared).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: whatever ends a wait ends it while the request looks")]
    [InlineData("cancellation", typeof(OperationCanceledException))]
    [InlineData("timeout", typeof(TransactionLockTimeoutException))]
    [InlineData("owner ended", typeof(TransactionAbortedException))]
    public async Task AcquireAsync_EndedWhileLooking_ShouldThrowAndLeaveTheQueue(string cause, Type expected)
    {
        // Arrange: a request that did not look would return to its caller before its end.
        using var looks = new LongLooks(1);
        var locks = looks.Locks;
        locks.EnterEngineMode(_ => false, () => false, "look");
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        using var cancellation = new CancellationTokenSource();
        var ended = looks.Request(_two, _resource, cancellation.Token, cause == "timeout" ? TimeSpan.FromMilliseconds(100) : TimeSpan.Zero);
        if (cause != "timeout") { looks.WaitForLooking(1); }

        // Act
        switch (cause)
        {
            case "cancellation": cancellation.Cancel(); break;
            case "owner ended": locks.ReleaseAll(_two); break;
        }

        // Assert
        var wait = await ended.WaitAsync(_deadlock);
        wait.IsCompleted.ShouldBeTrue();
        (await Record.ExceptionAsync(() => wait)).ShouldBeAssignableTo(expected);
        locks.LookingCount.ShouldBe(0);
        locks.ReleaseAll(_one);
        locks.TryAcquire(_three, _resource, LockMode.Exclusive).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: a request that would close a cycle is refused while the other one looks")]
    public async Task AcquireAsync_CycleThroughALookingRequest_ShouldRefuseTheOneThatClosesIt()
    {
        // Arrange: each of the two holds what the other one asks for.
        using var looks = new LongLooks(1);
        var locks = looks.Locks;
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        locks.TryAcquire(_two, _other, LockMode.Exclusive).ShouldBeTrue();
        var looking = looks.Request(_two, _resource);
        looks.WaitForLooking(1);

        // Act
        var closing = await looks.Request(_one, _other).WaitAsync(_deadlock);

        // Assert: the victim's end lets the other one go on, awake.
        await Should.ThrowAsync<TransactionDeadlockException>(() => closing);
        locks.LookingCount.ShouldBe(1);
        locks.ReleaseAll(_one);
        (await looking.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: a cycle that a new order of the queue breaks grants the request that looks")]
    public async Task AcquireAsync_QueueRepairMovesALookingRequest_ShouldGrantItAwake()
    {
        // Arrange: 2 and 3 look for the first lock. 1 shares it and will ask for the one that 3 holds.
        using var looks = new LongLooks(2);
        var locks = looks.Locks;
        locks.TryAcquire(_one, _resource, LockMode.Shared).ShouldBeTrue();
        locks.TryAcquire(_three, _other, LockMode.Exclusive).ShouldBeTrue();
        var second = looks.Request(_two, _resource);
        looks.WaitForLooking(1);
        var third = looks.Request(_three, _resource, mode: LockMode.Shared);
        looks.WaitForLooking(2);

        // Act: 1 waits for 3, 3 for 2 in the queue, and 2 for 1. 3 can share with 1, so it goes in front of 2.
        var closing = looks.Request(_one, _other);

        // Assert
        (await third.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        second.IsCompleted.ShouldBeFalse();
        locks.ReleaseAll(_three);
        await closing.Unwrap().WaitAsync(_deadlock);
        second.IsCompleted.ShouldBeFalse();
        locks.ReleaseAll(_one);
        (await second.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: looks in vain make the looks rare, up to one of 64 requests")]
    public async Task AcquireAsync_LooksInVain_ShouldLookLessAndLess()
    {
        // Arrange: eight looks in vain use up the credit.
        using var looks = new LongLooks(1);
        looks.Locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        for (int i = 0; i < 8; i++)
        {
            await looks.LookInVainAsync(_resource);
        }

        // Act and assert: the call of a request that does not look returns, although nobody releases the lock.
        foreach (int every in new[] { 16, 32, 64, 64, 64 })
        {
            await looks.WaitWithoutLookingAsync(_resource, every - 1);
            await looks.LookInVainAsync(_resource);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: one look that finds its grant brings the looking back")]
    public async Task AcquireAsync_LookFindsItsGrant_ShouldLookAgain()
    {
        // Arrange: no credit, and one look of 32 requests.
        using var looks = new LongLooks(1);
        looks.Locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        for (int i = 0; i < 8; i++)
        {
            await looks.LookInVainAsync(_resource);
        }

        await looks.WaitWithoutLookingAsync(_resource, 15);
        await looks.LookInVainAsync(_resource);
        await looks.WaitWithoutLookingAsync(_resource, 31);

        // Act
        await looks.HandOverAsync(_one, _two, _resource);

        // Assert: the next eight requests look. In vain, so the looks are rare again after them.
        for (int i = 0; i < 8; i++)
        {
            await looks.LookInVainAsync(_resource);
        }

        await looks.WaitWithoutLookingAsync(_resource, 15);
        await looks.LookInVainAsync(_resource);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: a look that finds its grant makes up for one in vain while requests look")]
    public async Task AcquireAsync_LookFindsItsGrantInBetween_ShouldMakeUpForOneInVain()
    {
        // Arrange: seven of the eight looks in vain.
        using var looks = new LongLooks(1);
        looks.Locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        for (int i = 0; i < 7; i++)
        {
            await looks.LookInVainAsync(_resource);
        }

        // Act
        await looks.HandOverAsync(_one, _two, _resource);

        // Assert: two more requests look.
        await looks.LookInVainAsync(_resource);
        await looks.LookInVainAsync(_resource);
        await looks.WaitWithoutLookingAsync(_resource, 15);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: many looks that found their grant do not count for more than eight in vain")]
    public async Task AcquireAsync_ManyGrantsWhileLooking_ShouldStillStopAfterEightInVain()
    {
        // Arrange
        using var looks = new LongLooks(1);
        looks.Locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        for (int i = 0; i < 3; i++)
        {
            await looks.HandOverAsync(_one, _two, _resource);
            await looks.HandOverAsync(_two, _one, _resource);
        }

        // Act
        for (int i = 0; i < 8; i++)
        {
            await looks.LookInVainAsync(_resource);
        }

        // Assert
        await looks.WaitWithoutLookingAsync(_resource, 15);
        await looks.LookInVainAsync(_resource);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: the second request looks twice as long as the first")]
    public async Task AcquireAsync_SecondInTheQueue_ShouldLookForTwoGrants()
    {
        // Arrange: the first request has looked in vain and sleeps.
        using var looks = new LongLooks(2);
        var locks = looks.Locks;
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        locks.LookTime = TimeSpan.FromMilliseconds(100);
        long started = Stopwatch.GetTimestamp();
        var first = await looks.Request(_two, _resource).WaitAsync(_deadlock);
        var firstLook = Stopwatch.GetElapsedTime(started);

        // Act
        started = Stopwatch.GetTimestamp();
        var second = await looks.Request(_three, _resource).WaitAsync(_deadlock);
        var secondLook = Stopwatch.GetElapsedTime(started);

        // Assert
        firstLook.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(100));
        secondLook.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(200));
        locks.ReleaseAll(_one);
        await first.WaitAsync(_deadlock);
        locks.ReleaseAll(_two);
        await second.WaitAsync(_deadlock);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: a request far from the front sleeps at once")]
    public async Task AcquireAsync_BehindTheFirstRequests_ShouldNotLook()
    {
        // Arrange: the first request has slept since its look of no time. Nobody looks.
        using var looks = new LongLooks(1);
        var locks = looks.Locks;
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        locks.LookTime = TimeSpan.Zero;
        var first = await looks.Request(_two, _resource).WaitAsync(_deadlock);
        locks.LookTime = TimeSpan.FromHours(1);

        // Act: the call returns although nobody releases anything.
        var second = await looks.Request(_three, _resource).WaitAsync(_deadlock);

        // Assert
        first.IsCompleted.ShouldBeFalse();
        second.IsCompleted.ShouldBeFalse();
        locks.LookingCount.ShouldBe(0);
        locks.ReleaseAll(_one);
        await first.WaitAsync(_deadlock);
        second.IsCompleted.ShouldBeFalse();
        locks.ReleaseAll(_two);
        await second.WaitAsync(_deadlock);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: requests for other locks do not add to those that look")]
    public async Task AcquireAsync_OthersLookAlready_ShouldNotLook()
    {
        // Arrange
        using var looks = new LongLooks(1);
        var locks = looks.Locks;
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        locks.TryAcquire(_one, _other, LockMode.Exclusive).ShouldBeTrue();
        var first = looks.Request(_two, _resource);
        looks.WaitForLooking(1);

        // Act
        var second = await looks.Request(_three, _other).WaitAsync(_deadlock);

        // Assert
        second.IsCompleted.ShouldBeFalse();
        looks.WaitForLooking(1);
        locks.ReleaseAll(_one);
        (await first.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        await second.WaitAsync(_deadlock);
        locks.LookingCount.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: requests that look and requests that sleep are granted in the order of the queue")]
    public async Task AcquireAsync_TwoLookAndTwoSleep_ShouldBeGrantedInTheirOrder()
    {
        // Arrange
        using var looks = new LongLooks(2);
        var locks = looks.Locks;
        locks.TryAcquire(_one, _resource, LockMode.Exclusive).ShouldBeTrue();
        var requests = new Task<Task>[4];
        for (int i = 0; i < requests.Length; i++)
        {
            requests[i] = looks.Request(new((ulong)i + 2), _resource);
            if (i < 2) { looks.WaitForLooking(i + 1); }
            else { await requests[i].WaitAsync(_deadlock); }
        }

        // Act and assert: each release grants the next one and nobody else.
        var waits = Array.ConvertAll(requests, request => request.Unwrap());
        for (int i = 0; i < requests.Length; i++)
        {
            locks.ReleaseAll(new((ulong)i + 1));
            await waits[i].WaitAsync(_deadlock);
            for (int later = i + 1; later < requests.Length; later++)
            {
                waits[later].IsCompleted.ShouldBeFalse();
            }

            looks.WaitForLooking(Math.Max(0, 1 - i));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock wait: at most two requests look, the first one for 150 microseconds, one below four cores and none with one core")]
    public void LookTime_ByDefault_ShouldLeaveTheOtherCoresAlone()
    {
        // Act
        var locks = new LockManager();

        // Assert
        locks.LookTime.ShouldBe(TimeSpan.FromMicroseconds(150));
        locks.MaxLooking.ShouldBe(Environment.ProcessorCount switch { 1 => 0, < 4 => 1, _ => 2 });
    }

    // A lock manager whose requests look for an hour. A look that a failed test leaves behind ends with the test.
    private sealed class LongLooks : IDisposable
    {
        private ulong _next = 100;

        public LongLooks(int maxLooking)
        {
            Locks = new LockManager { LookTime = TimeSpan.FromHours(1), MaxLooking = maxLooking };
        }

        public LockManager Locks { get; }

        // A thread of its own: a request that looks blocks its caller. The outer task ends when the call returns.
        public Task<Task> Request(
            TransactionSequence owner,
            LockResource resource,
            CancellationToken cancellationToken = default,
            TimeSpan timeout = default,
            LockMode mode = LockMode.Exclusive)
            => DedicatedTestTask.Run<Task>(() =>
            {
                using var scope = timeout == TimeSpan.Zero ? null : Locks.EnterLockTimeout(timeout);
                return Locks.AcquireAsync(owner, resource, mode, cancellationToken).AsTask();
            }, CancellationToken.None);

        public void WaitForLooking(int count)
            => SpinWait.SpinUntil(() => Locks.LookingCount == count, _deadlock).ShouldBeTrue();

        // The next request looks, and its end comes before its grant.
        public async Task LookInVainAsync(LockResource resource)
        {
            var owner = new TransactionSequence(_next++);
            var request = Request(owner, resource);
            WaitForLooking(1);
            Locks.ReleaseAll(owner);
            await Should.ThrowAsync<TransactionAbortedException>(async () => await await request.WaitAsync(_deadlock));
        }

        // The next requests sleep at once. One that looked would hold their thread.
        public async Task WaitWithoutLookingAsync(LockResource resource, int count)
        {
            await DedicatedTestTask.Run(async () =>
            {
                for (int i = 0; i < count; i++)
                {
                    var owner = new TransactionSequence(_next++);
                    var wait = Locks.AcquireAsync(owner, resource, LockMode.Exclusive).AsTask();
                    wait.IsCompleted.ShouldBeFalse();
                    Locks.ReleaseAll(owner);
                    await Should.ThrowAsync<TransactionAbortedException>(() => wait);
                }
            }).WaitAsync(_deadlock);
        }

        // The next request looks and is granted meanwhile.
        public async Task HandOverAsync(TransactionSequence holder, TransactionSequence next, LockResource resource)
        {
            var request = Request(next, resource);
            WaitForLooking(1);
            Locks.ReleaseAll(holder);
            (await request.WaitAsync(_deadlock)).IsCompletedSuccessfully.ShouldBeTrue();
        }

        public void Dispose() => Locks.LookTime = TimeSpan.Zero;
    }
}
