using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// Uses the lock manager from several threads at once, on resources and owners of every partition
/// (#1544): no two owners hold conflicting modes, no wake-up is lost, a cycle of held locks fails one
/// request, queued requests keep their order, and nothing is listed once every owner ended.
/// </summary>
public class LockManagerConcurrencyTests
{
    private const int threads = 6;
    private static readonly TimeSpan _ceiling = TimeSpan.FromMinutes(1);

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: random requests, marks, savepoints, cancellations and ends keep the modes exclusive and leave an empty table (#1544)")]
    [InlineData(1, 6)]
    [InlineData(2, 16)]
    [InlineData(3, 64)]
    [InlineData(4, 64)]
    public async Task AcquireAsync_RandomScheduleFromSeveralThreads_ShouldKeepModesExclusiveAndEmptyTheTableAsync(int seed, int resources)
    {
        // Arrange
        var locks = new LockManager();
        var holders = new HolderTable(resources);
        var tally = new Tally();
        using var ceiling = new CancellationTokenSource(_ceiling);
        long owners = 0;

        // Act: a lost wake-up or an unseen deadlock leaves a thread waiting until the ceiling.
        await RunThreadsAsync(async thread =>
        {
            var random = new Random((seed * 1_000) + thread);

            for (int i = 0; i < 6_000; i++)
            {
                var owner = new TransactionSequence((ulong)Interlocked.Increment(ref owners));

                // The resource most asked for changes, so each partition has its turn.
                int hot = i / 20 % resources;
                await RunOwnerAsync(locks, holders, owner, hot, random, tally, ceiling.Token);
            }
        });

        // Assert
        ceiling.IsCancellationRequested.ShouldBeFalse();
        holders.Violations.ShouldBe(0);
        tally.Granted.ShouldBeGreaterThan(0);
        tally.Waited.ShouldBeGreaterThan(0);
        tally.Deadlocks.ShouldBeGreaterThan(0);
        tally.Canceled.ShouldBeGreaterThan(0);
        tally.Ended.ShouldBeGreaterThan(0);
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
        locks.ScopeGrantCounts.ShouldBeNull();
        holders.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: owners that close a cycle at the same moment lose exactly one request (#1544)")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task AcquireAsync_CycleClosedFromSeveralThreads_ShouldFailExactlyOneRequestAsync(int size)
    {
        // Arrange
        const int rounds = 1_000;
        var locks = new LockManager();
        using var barrier = new Barrier(size);
        int[] victims = new int[rounds];

        // Act: each thread holds its own resource and asks for its neighbor's.
        await RunThreadsAsync(async thread =>
        {
            for (int round = 0; round < rounds; round++)
            {
                var owner = new TransactionSequence((ulong)((round * size) + thread + 1));
                var own = LockResource.Entry((ulong)round, (ulong)(thread * 7));
                var next = LockResource.Entry((ulong)round, (ulong)((thread + 1) % size * 7));
                locks.TryAcquire(owner, own, LockMode.Exclusive).ShouldBeTrue();
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();

                try
                {
                    await locks.AcquireAsync(owner, next, LockMode.Exclusive).AsTask().WaitAsync(_ceiling);
                }
                catch (TransactionDeadlockException)
                {
                    Interlocked.Increment(ref victims[round]);
                }

                locks.ReleaseAll(owner);
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();
            }
        }, size);

        // Assert
        victims.ShouldAllBe(count => count == 1);
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: exclusive requests are granted in the order they queued while other threads use other resources (#1544)")]
    public async Task ReleaseAll_ExclusiveRequestsQueuedDuringOtherWork_ShouldGrantInQueueOrderAsync()
    {
        // Arrange
        const int rounds = 300;
        const int queue = 8;
        var locks = new LockManager();
        var contested = LockResource.Entry(1, 1);
        int done = 0;
        var orders = new List<int[]>();

        // Act
        await RunThreadsAsync(async thread =>
        {
            if (thread != 0)
            {
                for (int i = 0; Volatile.Read(ref done) == 0; i++)
                {
                    var owner = new TransactionSequence((ulong)((i * threads) + thread + 1_000_000));
                    locks.TryAcquire(owner, LockResource.Entry(2, (ulong)((i % 50 * threads) + thread)), LockMode.Exclusive).ShouldBeTrue();
                    locks.ReleaseAll(owner);
                }

                return;
            }

            try
            {
                for (int round = 0; round < rounds; round++)
                {
                    var first = new TransactionSequence((ulong)((round * 100) + 1));
                    locks.TryAcquire(first, contested, LockMode.Exclusive).ShouldBeTrue();
                    var order = new List<int>();
                    var waits = new Task[queue];

                    for (int i = 0; i < queue; i++)
                    {
                        waits[i] = QueueAsync(new TransactionSequence((ulong)((round * 100) + 2 + i)), i, order);
                        waits[i].IsCompleted.ShouldBeFalse();
                    }

                    locks.ReleaseAll(first);
                    await Task.WhenAll(waits).WaitAsync(_ceiling);
                    orders.Add([.. order]);
                }
            }
            finally
            {
                Volatile.Write(ref done, 1);
            }
        });

        // Assert
        int[] queued = [.. Enumerable.Range(0, queue)];
        orders.Count.ShouldBe(rounds);
        orders.ShouldAllBe(order => order.SequenceEqual(queued));
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));

        async Task QueueAsync(TransactionSequence owner, int place, List<int> order)
        {
            await locks.AcquireAsync(owner, contested, LockMode.Exclusive);

            // The resource is held exclusively here.
            order.Add(place);
            locks.ReleaseAll(owner);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: releases that wake queues on different resources at once grant every request (#1544)")]
    public async Task ReleaseAll_QueuesOnSeveralResourcesAtOnce_ShouldGrantEveryRequestAsync()
    {
        // Arrange
        const int rounds = 2_000, clients = 4, resources = 8, owners = resources + 1;
        var locks = new LockManager();
        using var barrier = new Barrier(clients);

        await RunThreadsAsync(client =>
        {
            for (int round = 0; round < rounds; round++)
            {
                // Each client holds resources of its own, with one request queued on each.
                ulong first = (ulong)((((round * clients) + client) * owners) + 1);
                var holder = new TransactionSequence(first);
                var requests = new Task[resources];

                for (int i = 0; i < resources; i++)
                {
                    var resource = LockResource.Entry(1, (ulong)((client * resources) + i));
                    locks.TryAcquire(holder, resource, LockMode.Exclusive).ShouldBeTrue();
                    requests[i] = locks.AcquireAsync(new TransactionSequence(first + (ulong)i + 1), resource, LockMode.Exclusive).AsTask();
                }

                // Act
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                locks.ReleaseAll(holder);

                // Assert
                Task.WaitAll(requests, _ceiling).ShouldBeTrue();

                for (int i = 0; i < resources; i++)
                {
                    locks.ReleaseAll(new TransactionSequence(first + (ulong)i + 1));
                }
            }

            return Task.CompletedTask;
        }, clients);

        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: a stream of shared requests from several threads never passes a queued exclusive request (#1544)")]
    public async Task TryAcquire_SharedStreamDuringAQueuedExclusiveRequest_ShouldBeRefusedAsync()
    {
        // Arrange
        const int waits = 200;
        var locks = new LockManager();
        var resource = LockResource.Entry(1, 1);
        using var ceiling = new CancellationTokenSource(_ceiling);
        long owners = 0;
        long phase = 0;
        int passed = 0;
        int waited = 0;
        int done = 0;

        // Act: the phase is odd while the exclusive request is queued or granted.
        await RunThreadsAsync(async thread =>
        {
            if (thread != 0)
            {
                while (Volatile.Read(ref done) == 0)
                {
                    var reader = new TransactionSequence((ulong)Interlocked.Increment(ref owners));
                    long before = Volatile.Read(ref phase);
                    bool granted = locks.TryAcquire(reader, resource, LockMode.Shared);

                    if (granted && before % 2 == 1 && Interlocked.Read(ref phase) == before)
                    {
                        Interlocked.Increment(ref passed);
                    }

                    locks.ReleaseAll(reader);
                }

                return;
            }

            try
            {
                while (waited < waits && !ceiling.IsCancellationRequested)
                {
                    var writer = new TransactionSequence((ulong)Interlocked.Increment(ref owners));
                    var grant = locks.AcquireAsync(writer, resource, LockMode.Exclusive);
                    Interlocked.Increment(ref phase);

                    if (!grant.IsCompleted) { waited++; }

                    await grant.AsTask().WaitAsync(_ceiling);
                    Thread.SpinWait(200);
                    Interlocked.Increment(ref phase);
                    locks.ReleaseAll(writer);
                    Thread.SpinWait(200);
                }
            }
            finally
            {
                Volatile.Write(ref done, 1);
            }
        });

        // Assert
        passed.ShouldBe(0);
        waited.ShouldBe(waits);
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: a request under way while its owner ends is granted and given back or fails, and fails nobody else (#1544)")]
    public async Task AcquireAsync_WhileItsOwnerEnds_ShouldLeaveNothingAndFailNobodyElseAsync()
    {
        // Arrange
        const int rounds = 12_000;
        const int held = 100;
        var locks = new LockManager();
        using var barrier = new Barrier(2);

        // Act: one thread ends the owner while the other asks for a resource somebody else holds.
        await RunThreadsAsync(async thread =>
        {
            var random = new Random(thread);

            for (int round = 0; round < rounds; round++)
            {
                var ending = new TransactionSequence((ulong)((round * 2) + 1));
                var other = new TransactionSequence((ulong)((round * 2) + 2));
                var wanted = LockResource.Entry(3, (ulong)round);

                if (thread == 0)
                {
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    Thread.SpinWait(random.Next(400));
                    locks.ReleaseAll(ending);
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    continue;
                }

                for (int i = 0; i < held; i++)
                {
                    locks.TryAcquire(ending, LockResource.Entry(2, (ulong)i), LockMode.Exclusive).ShouldBeTrue();
                }

                locks.TryAcquire(other, wanted, LockMode.Exclusive).ShouldBeTrue();
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                Thread.SpinWait(random.Next(400));
                var request = locks.AcquireAsync(ending, wanted, LockMode.Exclusive).AsTask();

                // Assert
                switch (round % 3)
                {
                    case 0:
                        // The other's end can grant the request.
                        locks.ReleaseAll(other);
                        barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                        locks.ReleaseAll(ending);
                        await OutcomeAsync(request);
                        break;

                    case 1:
                        // The other keeps the resource, so only the end can finish the request.
                        barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                        locks.ReleaseAll(ending);
                        (await OutcomeAsync(request)).ShouldBeOfType<TransactionAbortedException>();
                        break;

                    default:
                        // Once a lock of the ending owner is gone, waiting for its last one closes no cycle.
                        bool begun = locks.HeldModes(ending, LockResource.Entry(2, held - 1)) == 0;
                        var next = begun ? locks.AcquireAsync(other, LockResource.Entry(2, 0), LockMode.Exclusive).AsTask() : Task.CompletedTask;
                        (await OutcomeAsync(next)).ShouldBeNull();
                        barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                        locks.ReleaseAll(ending);
                        await OutcomeAsync(request);
                        break;
                }

                locks.ReleaseAll(other);
                locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
                barrier.SignalAndWait(_ceiling).ShouldBeTrue();
            }
        }, 2);

        static async Task<Exception?> OutcomeAsync(Task request)
        {
            try
            {
                await request.WaitAsync(_ceiling);
                return null;
            }
            catch (TransactionAbortedException exception)
            {
                return exception;
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: an end that meets a statement being given back returns with every lock free (#1544)")]
    public async Task ReleaseAll_WhileAStatementIsGivenBack_ShouldReturnWithEveryLockFreeAsync()
    {
        // Arrange
        const int rounds = 2_000, grants = 50;
        var locks = new LockManager();
        using var barrier = new Barrier(2);
        LockStatementMark mark = default;

        // Act
        await RunThreadsAsync(thread =>
        {
            for (int round = 0; round < rounds; round++)
            {
                var ending = new TransactionSequence((ulong)((round * 2) + 1));
                var next = new TransactionSequence((ulong)((round * 2) + 2));

                if (thread == 0)
                {
                    mark = locks.MarkStatement(ending);
                    Take(ending);
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    Thread.SpinWait(round % 200);
                    locks.ReleaseAll(ending);

                    // Assert
                    Take(next);
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    locks.ReleaseAll(next);
                    locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
                }
                else
                {
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    locks.ReleaseSince(mark);
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                }
            }

            return Task.CompletedTask;
        }, 2);

        void Take(TransactionSequence owner)
        {
            for (int i = 0; i < grants; i++)
            {
                locks.TryAcquire(owner, LockResource.Entry(1, (ulong)i), LockMode.Exclusive).ShouldBeTrue();
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: a grant made while two releases of its owner run at once can still be given back (#1544)")]
    public async Task ReleaseAll_TwiceAtOnceWithALateRequest_ShouldNotForgetTheLateGrantAsync()
    {
        // Arrange
        const int rounds = 2_000, grants = 200;
        var locks = new LockManager();
        using var barrier = new Barrier(3);

        // Act: the release of the transaction manager and one of a late caller meet, and another
        // late request of the owner is granted between them.
        await RunThreadsAsync(thread =>
        {
            for (int round = 0; round < rounds; round++)
            {
                var ending = new TransactionSequence((ulong)(round + 1));

                if (thread == 2)
                {
                    for (int i = 0; i < grants; i++)
                    {
                        locks.TryAcquire(ending, LockResource.Entry(1, (ulong)i), LockMode.Exclusive).ShouldBeTrue();
                    }
                }

                barrier.SignalAndWait(_ceiling).ShouldBeTrue();

                if (thread == 2)
                {
                    // Without a pause, so that a try waits when the first release drops the owner.
                    long started = Stopwatch.GetTimestamp();

                    while (!locks.TryAcquire(ending, LockResource.Entry(2, 1), LockMode.Exclusive))
                    {
                        Stopwatch.GetElapsedTime(started).ShouldBeLessThan(_ceiling);
                    }
                }
                else
                {
                    locks.ReleaseAll(ending);
                }

                barrier.SignalAndWait(_ceiling).ShouldBeTrue();

                // Assert
                if (thread == 2)
                {
                    locks.ReleaseAll(ending);
                    locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
                }
            }

            return Task.CompletedTask;
        }, 3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: a statement or savepoint given back leaves only the grants from before it listed (#1544)")]
    public void ReleaseSince_AndRollback_ShouldListOnlyTheGrantsLeft()
    {
        // Arrange
        var locks = new LockManager();
        var owner = new TransactionSequence(1);
        Take(0, 3);
        var mark = locks.MarkStatement(owner);
        Take(2, 6);

        // Act
        locks.ReleaseSince(mark);
        var afterStatement = locks.TableCounts;
        var marker = new TransactionUndoMarker(default);
        locks.CreateUndoMarker(owner, marker);
        Take(2, 8);
        locks.RollbackToUndoMarker(owner, marker);
        var afterRollback = locks.TableCounts;
        var savepoints = locks.ScopeGrantCounts;
        Take(5, 6);
        locks.ReleaseAll(owner);

        // Assert
        afterStatement.ShouldBe((3, 1, 3, 0, 0));
        afterRollback.ShouldBe((3, 1, 3, 0, 0));
        savepoints.ShouldBe((1, 0));
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));

        void Take(int first, int end)
        {
            for (int i = first; i < end; i++)
            {
                locks.TryAcquire(owner, LockResource.Entry(1, (ulong)i), LockMode.Exclusive).ShouldBeTrue();
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: an owner that keeps its locks after its end has no request left (#1544)")]
    public async Task AbandonPending_QueuedRequest_ShouldLeaveOnlyTheGrantsAsync()
    {
        // Arrange
        var locks = new LockManager();
        var ended = new TransactionSequence(1);
        var other = new TransactionSequence(2);
        locks.TryAcquire(ended, LockResource.Entry(1, 1), LockMode.Exclusive).ShouldBeTrue();
        locks.TryAcquire(other, LockResource.Entry(1, 2), LockMode.Exclusive).ShouldBeTrue();
        var request = locks.AcquireAsync(ended, LockResource.Entry(1, 2), LockMode.Exclusive).AsTask();
        var queued = locks.TableCounts;

        // Act
        locks.AbandonPending(ended);

        // Assert
        await Should.ThrowAsync<TransactionAbortedException>(() => request.WaitAsync(_ceiling));
        queued.ShouldBe((2, 2, 2, 1, 1));
        locks.TableCounts.ShouldBe((2, 2, 2, 0, 0));
        locks.ReleaseAll(ended);
        locks.ReleaseAll(other);
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: no granted request runs on before every lock of the ended owner is gone (#1544)")]
    public async Task ReleaseAll_SeveralQueues_ShouldReleaseEverythingBeforeTheFirstGrantRunsOnAsync()
    {
        // Arrange
        const int resources = 40;
        var locks = new LockManager();
        var ending = new TransactionSequence(1);
        var waits = new Task[resources];
        int notified = 0;
        int stillHeld = 0;

        for (int i = 0; i < resources; i++)
        {
            locks.TryAcquire(ending, LockResource.Entry(1, (ulong)i), LockMode.Exclusive).ShouldBeTrue();
        }

        for (int i = 0; i < resources; i++)
        {
            waits[i] = locks.AcquireAsync(new TransactionSequence((ulong)(i + 2)), LockResource.Entry(1, (ulong)i), LockMode.Exclusive).AsTask();
        }

        locks.BeforeGrantNotification = () =>
        {
            notified++;

            for (int i = 0; i < resources; i++)
            {
                if (locks.HeldModes(ending, LockResource.Entry(1, (ulong)i)) != 0) { stillHeld++; }
            }
        };

        // Act
        locks.ReleaseAll(ending);
        await Task.WhenAll(waits).WaitAsync(_ceiling);

        // Assert
        notified.ShouldBe(resources);
        stillHeld.ShouldBe(0);
        locks.TableCounts.ShouldBe((resources, resources, resources, 0, 0));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock partitions: a resource taken after its last request was canceled stays held while the holder's end wakes the queue (#1544)")]
    public async Task ReleaseAll_LastQueuedRequestCanceledMeanwhile_ShouldKeepTheNextGrantAsync()
    {
        // Arrange
        const int rounds = 20_000;
        var locks = new LockManager();
        using var barrier = new Barrier(3);
        int canceled = 0;

        // Act: one thread ends the holder, one cancels the only request queued behind it, and one
        // takes the resource as soon as it can. The canceled request's owner has another one queued,
        // so the end wakes the queue in a second step.
        await RunThreadsAsync(async thread =>
        {
            for (int round = 0; round < rounds; round++)
            {
                var resource = LockResource.Entry(1, (ulong)round);
                var other = LockResource.Entry(2, (ulong)round);
                var holder = new TransactionSequence((ulong)((round * 3) + 1));
                var waiting = new TransactionSequence((ulong)((round * 3) + 2));
                var next = new TransactionSequence((ulong)((round * 3) + 3));

                if (thread == 0)
                {
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    Thread.SpinWait(round % 7);
                    locks.ReleaseAll(holder);
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                }
                else if (thread == 1)
                {
                    using var cancel = new CancellationTokenSource();
                    locks.TryAcquire(holder, other, LockMode.Exclusive).ShouldBeTrue();
                    locks.TryAcquire(holder, resource, LockMode.Exclusive).ShouldBeTrue();
                    var wait = locks.AcquireAsync(waiting, resource, LockMode.Exclusive, cancel.Token).AsTask();
                    var otherWait = locks.AcquireAsync(waiting, other, LockMode.Exclusive).AsTask();
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    Thread.SpinWait(round % 5);
                    cancel.Cancel();

                    try
                    {
                        await wait;
                    }
                    catch (OperationCanceledException)
                    {
                        canceled++;
                    }

                    await otherWait.WaitAsync(_ceiling);
                    locks.ReleaseAll(waiting);
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                }
                else
                {
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();
                    SpinWait.SpinUntil(() => locks.TryAcquire(next, resource, LockMode.Exclusive), _ceiling).ShouldBeTrue();
                    barrier.SignalAndWait(_ceiling).ShouldBeTrue();

                    // Assert
                    locks.HeldModes(next, resource).ShouldNotBe((byte)0);
                    locks.ReleaseAll(next);
                }
            }
        }, 3);

        // Assert
        canceled.ShouldBeGreaterThan(0);
        locks.TableCounts.ShouldBe((0, 0, 0, 0, 0));
    }

    /// <summary>
    /// Runs one owner from its first request to its end: a few requests, some inside a statement
    /// that gives its resources back or a savepoint that is rolled back.
    /// </summary>
    private static async Task RunOwnerAsync(LockManager locks, HolderTable holders, TransactionSequence owner, int hot, Random random, Tally tally, CancellationToken ceiling)
    {
        var held = new Dictionary<int, byte>();

        try
        {
            int steps = random.Next(1, 5);

            for (int step = 0; step < steps; step++)
            {
                var before = new Dictionary<int, byte>(held);

                switch (random.Next(6))
                {
                    case 0:
                        // A statement that starts over keeps what the owner held at the mark, with
                        // the modes the statement added to it.
                        var mark = locks.MarkStatement(owner);
                        await RequestAsync(locks, holders, owner, held, hot, random, tally, ceiling);
                        await RequestAsync(locks, holders, owner, held, hot, random, tally, ceiling);
                        holders.GiveBack(held, held.Where(grant => before.ContainsKey(grant.Key)).ToDictionary());
                        locks.ReleaseSince(mark);
                        break;

                    case 1:
                        var marker = new TransactionUndoMarker(default);
                        locks.CreateUndoMarker(owner, marker);
                        await RequestAsync(locks, holders, owner, held, hot, random, tally, ceiling);
                        await RequestAsync(locks, holders, owner, held, hot, random, tally, ceiling);

                        if (random.Next(2) == 0)
                        {
                            holders.GiveBack(held, before);
                            locks.RollbackToUndoMarker(owner, marker);
                        }

                        locks.ReleaseUndoMarkers(owner, anyMarkers: false);
                        break;

                    default:
                        await RequestAsync(locks, holders, owner, held, hot, random, tally, ceiling);
                        break;
                }

                foreach (var (resource, modes) in held)
                {
                    ((locks.HeldModes(owner, holders.Resource(resource)) & modes) == modes).ShouldBeTrue();
                }
            }
        }
        catch (TransactionDeadlockException)
        {
            Interlocked.Increment(ref tally.Deadlocks);
        }
        finally
        {
            if (random.Next(8) == 0)
            {
                // An end that keeps its grants refuses every new one.
                locks.AbandonPending(owner);
                locks.TryAcquire(owner, LockResource.Entry(99, owner.Value), LockMode.Exclusive).ShouldBeFalse();
            }

            holders.GiveBack(held, new Dictionary<int, byte>());

            if (random.Next(5) == 0)
            {
                await EndWithRequestsAsync(locks, holders, owner, random, tally, ceiling);
            }
            else
            {
                locks.ReleaseAll(owner);
            }
        }
    }

    /// <summary>
    /// Ends the owner with one or two requests queued, or while it makes them. A caller whose
    /// transaction ended gives back what it was granted since, so the owner is released once more.
    /// </summary>
    private static async Task EndWithRequestsAsync(LockManager locks, HolderTable holders, TransactionSequence owner, Random random, Tally tally, CancellationToken ceiling)
    {
        var requests = new Task[random.Next(1, 3)];
        var end = random.Next(2) == 0 ? Task.Run(() => locks.ReleaseAll(owner), CancellationToken.None) : Task.CompletedTask;

        for (int i = 0; i < requests.Length; i++)
        {
            requests[i] = locks.AcquireAsync(owner, holders.Resource(random.Next(holders.Count)), LockMode.Exclusive, ceiling).AsTask();
        }

        await end;
        locks.ReleaseAll(owner);

        foreach (var request in requests)
        {
            try
            {
                await request;
            }
            catch (TransactionAbortedException)
            {
                Interlocked.Increment(ref tally.Ended);
            }
        }
    }

    private static async Task RequestAsync(LockManager locks, HolderTable holders, TransactionSequence owner, Dictionary<int, byte> held, int hot, Random random, Tally tally, CancellationToken ceiling)
    {
        int resource = random.Next(2) == 0 ? hot : random.Next(holders.Count);
        var mode = (LockMode)(random.Next(3) == 0 ? random.Next(5) : 3 + random.Next(2));

        switch (random.Next(8))
        {
            case 0:
                if (!locks.TryAcquire(owner, holders.Resource(resource), mode)) { return; }
                break;

            case 1:
                using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ceiling))
                {
                    var wait = locks.AcquireAsync(owner, holders.Resource(resource), mode, cancel.Token);

                    if (!wait.IsCompleted)
                    {
                        if (random.Next(2) == 0) { Thread.SpinWait(random.Next(2_000)); }
                        cancel.Cancel();
                    }

                    try
                    {
                        await wait;
                    }
                    catch (OperationCanceledException) when (!ceiling.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref tally.Canceled);
                        return;
                    }
                }
                break;

            default:
                var grant = locks.AcquireAsync(owner, holders.Resource(resource), mode, ceiling);
                if (!grant.IsCompleted) { Interlocked.Increment(ref tally.Waited); }
                await grant;
                break;
        }

        Interlocked.Increment(ref tally.Granted);
        holders.Take(held, resource, mode);
        if (random.Next(4) == 0) { Thread.SpinWait(random.Next(500)); }
    }

    private static async Task RunThreadsAsync(Func<int, Task> body, int count = threads)
    {
        // Each body has a thread of its own up to its first wait, and the pool's after it.
        await Task.WhenAll(Enumerable.Range(0, count).Select(thread =>
            Task.Factory.StartNew(() => body(thread), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap()));
    }

    /// <summary>
    /// What the threads believe each resource's holders are: a mode is counted after its grant and
    /// taken off before its release, so two owners counted at once held it at once.
    /// </summary>
    private sealed class HolderTable
    {
        private static readonly byte[] _conflicts =
        [
            Mask(LockMode.Exclusive, LockMode.IntentExclusive),
            Mask(LockMode.Update, LockMode.Exclusive, LockMode.IntentExclusive),
            Mask(LockMode.Shared, LockMode.Update, LockMode.Exclusive, LockMode.IntentShared, LockMode.IntentExclusive),
            Mask(LockMode.Exclusive),
            Mask(LockMode.Shared, LockMode.Update, LockMode.Exclusive),
        ];

        private readonly int[] _holders;
        private int _violations;

        public HolderTable(int count)
        {
            Count = count;
            _holders = new int[count * 5];
        }

        public int Count { get; }

        public int Violations => Volatile.Read(ref _violations);

        public LockResource Resource(int index) => LockResource.Entry((ulong)(index % 4), (ulong)index);

        public void Take(Dictionary<int, byte> held, int resource, LockMode mode)
        {
            held.TryGetValue(resource, out byte modes);
            byte bit = Mask(mode);

            if ((modes & bit) == 0)
            {
                held[resource] = (byte)(modes | bit);
                Interlocked.Increment(ref _holders[(resource * 5) + (int)mode]);
            }

            for (int other = 0; other < 5; other++)
            {
                if ((_conflicts[(int)mode] & (1 << other)) != 0)
                {
                    int own = (held[resource] >> other) & 1;

                    if (Volatile.Read(ref _holders[(resource * 5) + other]) != own)
                    {
                        Interlocked.Increment(ref _violations);
                    }
                }
            }
        }

        public void GiveBack(Dictionary<int, byte> held, Dictionary<int, byte> kept)
        {
            foreach (var (resource, modes) in held)
            {
                kept.TryGetValue(resource, out byte keeps);

                for (int mode = 0; mode < 5; mode++)
                {
                    if (((modes & ~keeps) & (1 << mode)) != 0)
                    {
                        Interlocked.Decrement(ref _holders[(resource * 5) + mode]);
                    }
                }
            }

            held.Clear();

            foreach (var (resource, modes) in kept)
            {
                held[resource] = modes;
            }
        }

        public void ShouldBeEmpty() => _holders.ShouldAllBe(count => count == 0);

        private static byte Mask(params ReadOnlySpan<LockMode> modes)
        {
            int mask = 0;

            foreach (var mode in modes)
            {
                mask |= 1 << (int)mode;
            }

            return (byte)mask;
        }
    }

    private sealed class Tally
    {
        public int Granted;
        public int Waited;
        public int Deadlocks;
        public int Canceled;
        public int Ended;
    }
}
