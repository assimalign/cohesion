using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions.Internal;

namespace Assimalign.Cohesion.Database.Transactions.Tests;

/// <summary>
/// A lock's entry stores one holder in place and the further ones in a list, and the lock table
/// finds entries by their resource.
/// </summary>
public class LockEntryTests
{
    private static readonly LockMode[] _modes = Enum.GetValues<LockMode>();
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: owners that come and go on a resource hold exactly the modes they were granted")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Holders_RandomGrantsAndReleases_ShouldEqualASimpleTable(int seed)
    {
        // Arrange: four owners meet on three resources, so an entry has none to four holders. The
        // simple table keeps each grant's modes and the step it began at.
        var random = new Random(seed);
        var manager = new LockManager();
        LockResource[] resources = [LockResource.Object(1), LockResource.Entry(1, 8), LockResource.Entry(1, 9)];
        var held = new Dictionary<(ulong Owner, LockResource Resource), (int Modes, int Since)>();
        var marks = new Dictionary<ulong, (LockStatementMark Mark, int Step)>();
        var savepoints = new Dictionary<ulong, (TransactionUndoMarker Marker, Dictionary<LockResource, (int Modes, int Since)> Held)>();
        int refused = 0;
        int shared = 0;
        int undone = 0;

        for (int step = 0; step < 20_000; step++)
        {
            // Act
            ulong owner = (ulong)random.Next(1, 5);
            var sequence = new TransactionSequence(owner);
            int action = random.Next(20);

            if (action < 2)
            {
                manager.ReleaseAll(sequence);
                marks.Remove(owner);
                savepoints.Remove(owner);

                foreach (var resource in resources)
                {
                    held.Remove((owner, resource));
                }
            }
            else if (action == 2)
            {
                marks[owner] = (manager.MarkStatement(sequence), step);
            }
            else if (action == 3 && marks.TryGetValue(owner, out var mark))
            {
                manager.ReleaseSince(mark.Mark);

                foreach (var resource in resources)
                {
                    undone += held.TryGetValue((owner, resource), out var grant) && grant.Since > mark.Step && held.Remove((owner, resource)) ? 1 : 0;
                }
            }
            else if (action == 4 && !savepoints.ContainsKey(owner))
            {
                var marker = new TransactionUndoMarker(default);
                manager.CreateUndoMarker(sequence, marker);
                marks.Remove(owner);
                savepoints[owner] = (marker, resources.Where(resource => held.ContainsKey((owner, resource))).ToDictionary(resource => resource, resource => held[(owner, resource)]));
            }
            else if (action == 5 && savepoints.TryGetValue(owner, out var savepoint))
            {
                manager.RollbackToUndoMarker(sequence, savepoint.Marker);

                foreach (var resource in resources)
                {
                    undone += held.Remove((owner, resource), out var before) && !savepoint.Held.ContainsValue(before) ? 1 : 0;

                    if (savepoint.Held.TryGetValue(resource, out var grant))
                    {
                        held[(owner, resource)] = grant;
                    }
                }
            }
            else if (action == 6 && savepoints.Remove(owner))
            {
                manager.ReleaseUndoMarkers(sequence, anyMarkers: false);
            }
            else
            {
                var resource = resources[random.Next(resources.Length)];
                var mode = _modes[random.Next(_modes.Length)];
                bool expected = held.All(grant => grant.Key.Owner == owner || grant.Key.Resource != resource || AreCompatible(grant.Value.Modes, mode));
                manager.TryAcquire(sequence, resource, mode).ShouldBe(expected, $"step {step}");

                if (expected)
                {
                    var (modes, since) = held.GetValueOrDefault((owner, resource), (0, step));
                    held[(owner, resource)] = (modes | (1 << (int)mode), since);
                }

                refused += expected ? 0 : 1;
            }

            // Assert
            foreach (var resource in resources)
            {
                for (ulong other = 1; other < 5; other++)
                {
                    ((int)manager.HeldModes(new TransactionSequence(other), resource)).ShouldBe(held.GetValueOrDefault((other, resource)).Modes, $"step {step}, owner {other}");
                }
            }

            manager.TableSize.Entries.ShouldBe(held.Keys.Select(grant => grant.Resource).Distinct().Count());
            shared += held.Keys.Count(grant => grant.Resource == resources[0]) > 2 ? 1 : 0;
        }

        refused.ShouldBeGreaterThan(1000);
        shared.ShouldBeGreaterThan(1000);
        undone.ShouldBeGreaterThan(200);

        for (ulong owner = 1; owner < 5; owner++)
        {
            manager.ReleaseAll(new TransactionSequence(owner));
            manager.MayOwn(new TransactionSequence(owner)).ShouldBeFalse();
        }

        manager.TableSize.Entries.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: the rollback to a savepoint does not bring back a lock its owner gave up since")]
    public void RollbackToUndoMarker_LockGivenUpSince_ShouldStayFree()
    {
        // Arrange: the owner makes a savepoint between a grant and its upgrade. Then the statement
        // that took the lock gives it up, and another owner that already held the resource takes it.
        var manager = new LockManager();
        var resource = LockResource.Entry(1, 1);
        var owner = new TransactionSequence(1);
        var other = new TransactionSequence(2);
        var marker = new TransactionUndoMarker(default);
        manager.TryAcquire(other, resource, LockMode.IntentShared).ShouldBeTrue();
        var mark = manager.MarkStatement(owner);
        manager.TryAcquire(owner, resource, LockMode.Update).ShouldBeTrue();
        manager.CreateUndoMarker(owner, marker);
        manager.TryAcquire(owner, resource, LockMode.Shared).ShouldBeTrue();
        manager.ReleaseSince(mark);
        manager.TryAcquire(other, resource, LockMode.Exclusive).ShouldBeTrue();

        // Act
        manager.RollbackToUndoMarker(owner, marker);

        // Assert
        manager.HeldModes(owner, resource).ShouldBe((byte)0);
        manager.HeldModes(other, resource).ShouldBe((byte)((1 << (int)LockMode.Exclusive) | (1 << (int)LockMode.IntentShared)));
        manager.ReleaseAll(other);
        manager.TableSize.Entries.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: a statement gives up all its locks after a part of it gave up its own")]
    public void ReleaseSince_AfterALaterMark_ShouldGiveUpTheEarlierLocks()
    {
        // Arrange
        var manager = new LockManager();
        var owner = new TransactionSequence(1);
        var statement = manager.MarkStatement(owner);
        manager.TryAcquire(owner, LockResource.Entry(1, 1), LockMode.Exclusive).ShouldBeTrue();
        var part = manager.MarkStatement(owner);
        manager.TryAcquire(owner, LockResource.Entry(1, 2), LockMode.Exclusive).ShouldBeTrue();
        manager.ReleaseSince(part);
        manager.HeldModes(owner, LockResource.Entry(1, 1)).ShouldBe((byte)(1 << (int)LockMode.Exclusive));

        // Act
        manager.ReleaseSince(statement);

        // Assert
        manager.HeldModes(owner, LockResource.Entry(1, 1)).ShouldBe((byte)0);
        manager.TableSize.Entries.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: a statement gives up all its locks after the rollback to a savepoint inside it")]
    public void ReleaseSince_AfterTheRollbackToASavepoint_ShouldGiveUpTheEarlierLocks()
    {
        // Arrange
        var manager = new LockManager();
        var owner = new TransactionSequence(1);
        var marker = new TransactionUndoMarker(default);
        var mark = manager.MarkStatement(owner);
        manager.TryAcquire(owner, LockResource.Entry(1, 1), LockMode.Exclusive).ShouldBeTrue();
        manager.CreateUndoMarker(owner, marker);
        manager.TryAcquire(owner, LockResource.Entry(1, 2), LockMode.Exclusive).ShouldBeTrue();
        manager.RollbackToUndoMarker(owner, marker);

        // Act
        manager.ReleaseSince(mark);

        // Assert
        manager.HeldModes(owner, LockResource.Entry(1, 1)).ShouldBe((byte)0);
        manager.TableSize.Entries.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: an owner that waits for a lock stays listed when it rolls back to a savepoint")]
    public async Task RollbackToUndoMarker_OwnerWithARequestQueued_ShouldKeepItListed()
    {
        // Arrange
        var manager = new LockManager();
        var resource = LockResource.Entry(1, 1);
        var owner = new TransactionSequence(1);
        var other = new TransactionSequence(2);
        var marker = new TransactionUndoMarker(default);
        manager.TryAcquire(other, resource, LockMode.Exclusive).ShouldBeTrue();
        manager.CreateUndoMarker(owner, marker);
        var waiting = manager.AcquireAsync(owner, resource, LockMode.Exclusive, CancellationToken.None).AsTask();

        // Act
        manager.RollbackToUndoMarker(owner, marker);

        // Assert
        manager.MayOwn(owner).ShouldBeTrue();
        manager.ReleaseAll(other);
        await waiting.WaitAsync(_limit);
        manager.ReleaseAll(owner);
        manager.MayOwn(owner).ShouldBeFalse();
        manager.TableSize.Entries.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: a lock that nobody else asks for takes little memory, and the table gives its places back")]
    public void TryAcquire_ManyLocksOfOneOwner_ShouldTakeLittleMemory()
    {
        // Arrange
        const int locks = 200_000;
        var manager = new LockManager();
        var owner = new TransactionSequence(1);
        manager.TryAcquire(owner, LockResource.Entry(1, 0), LockMode.Exclusive);
        manager.ReleaseAll(owner);
        long before = GC.GetAllocatedBytesForCurrentThread();

        // Act
        for (int i = 0; i < locks; i++)
        {
            manager.TryAcquire(owner, LockResource.Entry(1, (ulong)i), LockMode.Exclusive);
        }

        long perLock = (GC.GetAllocatedBytesForCurrentThread() - before) / locks;
        int places = manager.TableSize.Places;
        manager.ReleaseAll(owner);

        // Assert: an entry has 80 bytes. The rest is growth of the table and of the owner's list.
        // A list of its own for each queue would add 32.
        perLock.ShouldBeLessThan(180);
        places.ShouldBeGreaterThanOrEqualTo(locks);
        manager.TableSize.Entries.ShouldBe(0);
        manager.TableSize.Places.ShouldBeLessThanOrEqualTo(1024);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: a table that gives places back keeps the locks of the other owners")]
    public async Task ReleaseAll_ManyLocksBesideOtherOwners_ShouldKeepTheOthers()
    {
        // Arrange: one owner has many locks. Another one has some between them, and one request waits.
        const int locks = 50_000;
        var manager = new LockManager();
        var many = new TransactionSequence(1);
        var few = new TransactionSequence(2);
        var waiter = new TransactionSequence(3);

        for (int i = 0; i < locks; i++)
        {
            manager.TryAcquire(i % 500 == 0 ? few : many, LockResource.Entry(1, (ulong)i), LockMode.Exclusive).ShouldBeTrue();
        }

        var waiting = manager.AcquireAsync(waiter, LockResource.Entry(1, 500), LockMode.Shared, CancellationToken.None).AsTask();
        int before = manager.TableSize.Places;

        // Act
        manager.ReleaseAll(many);

        // Assert
        manager.TableSize.Entries.ShouldBe(locks / 500);
        manager.TableSize.Places.ShouldBeLessThan(before / 8);

        for (int i = 0; i < locks; i += 500)
        {
            manager.TryAcquire(many, LockResource.Entry(1, (ulong)i), LockMode.Shared).ShouldBeFalse();
        }

        waiting.IsCompleted.ShouldBeFalse();
        manager.ReleaseAll(few);
        await waiting.WaitAsync(_limit);
        manager.TableSize.Entries.ShouldBe(1);
        manager.ReleaseAll(waiter);
        manager.TableSize.Entries.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Lock entry: the holders stay right while requests wait and are granted, canceled or ended")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Holders_RandomWaits_ShouldEqualASimpleTable(int seed)
    {
        // Arrange: five owners meet on one resource, so granted waiters take the place of holders
        // that left. The simple table is a list of holders and a queue, for shared and exclusive
        // locks. The queue is first in, first out: nobody holds a mode here and asks for another.
        var random = new Random(seed);
        var manager = new LockManager();
        var resource = LockResource.Entry(1, 1);
        var held = new Dictionary<ulong, LockMode>();
        var queue = new List<(ulong Owner, LockMode Mode, Task Task, CancellationTokenSource Cancellation)>();
        int granted = 0;
        int together = 0;

        for (int step = 0; step < 5_000; step++)
        {
            // Act
            ulong owner = (ulong)random.Next(1, 6);
            var sequence = new TransactionSequence(owner);
            int place = queue.FindIndex(request => request.Owner == owner);

            if (place >= 0 && random.Next(2) == 0)
            {
                queue[place].Cancellation.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(queue[place].Task.WaitAsync(_limit));
                queue.RemoveAt(place);
            }
            else if (place >= 0 || held.ContainsKey(owner))
            {
                manager.ReleaseAll(sequence);
                held.Remove(owner);

                if (place >= 0)
                {
                    await Should.ThrowAsync<TransactionAbortedException>(queue[place].Task.WaitAsync(_limit));
                    queue.RemoveAt(place);
                }
            }
            else
            {
                var cancellation = new CancellationTokenSource();
                var mode = random.Next(3) == 0 ? LockMode.Exclusive : LockMode.Shared;
                queue.Add((owner, mode, manager.AcquireAsync(sequence, resource, mode, cancellation.Token).AsTask(), cancellation));
            }

            while (queue.Count != 0 && (held.Count == 0 || queue[0].Mode == LockMode.Shared && !held.ContainsValue(LockMode.Exclusive)))
            {
                await queue[0].Task.WaitAsync(_limit);
                held.Add(queue[0].Owner, queue[0].Mode);
                queue.RemoveAt(0);
                granted++;
            }

            // Assert
            for (ulong other = 1; other < 6; other++)
            {
                byte expected = held.TryGetValue(other, out var mode) ? (byte)(1 << (int)mode) : (byte)0;
                manager.HeldModes(new TransactionSequence(other), resource).ShouldBe(expected, $"step {step}, owner {other}");
            }

            queue.ShouldAllBe(request => !request.Task.IsCompleted, $"step {step}");
            manager.TableSize.Entries.ShouldBe(held.Count == 0 ? 0 : 1);
            together += held.Count > 1 && queue.Count != 0 ? 1 : 0;
        }

        granted.ShouldBeGreaterThan(1000);
        together.ShouldBeGreaterThan(200);

        for (ulong owner = 1; owner < 6; owner++)
        {
            manager.ReleaseAll(new TransactionSequence(owner));
        }

        manager.TableSize.Entries.ShouldBe(0);
    }

    // The matrix of the lock modes: Shared, Update, Exclusive, IntentShared, IntentExclusive.
    private static bool AreCompatible(int held, LockMode requested)
    {
        int allowed = requested switch
        {
            LockMode.Shared => Mask(LockMode.Shared, LockMode.Update, LockMode.IntentShared),
            LockMode.Update => Mask(LockMode.Shared, LockMode.IntentShared),
            LockMode.Exclusive => 0,
            LockMode.IntentShared => Mask(LockMode.Shared, LockMode.Update, LockMode.IntentShared, LockMode.IntentExclusive),
            _ => Mask(LockMode.IntentShared, LockMode.IntentExclusive),
        };

        return (held & ~allowed) == 0;
    }

    private static int Mask(params LockMode[] modes) => modes.Sum(mode => 1 << (int)mode);
}
