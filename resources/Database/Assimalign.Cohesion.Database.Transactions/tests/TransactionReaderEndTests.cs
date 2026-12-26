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
/// Tests the end of a transaction that only read, which leaves every table of the manager in one
/// step, against the ordinary end of a transaction that locked, wrote or made a savepoint; and what
/// the snapshots, the prune bound and the identity of a transaction rest on.
/// </summary>
public class TransactionReaderEndTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Reader end: a commit or rollback leaves no trace, and a second end is refused")]
    [InlineData(true, IsolationLevel.Snapshot)]
    [InlineData(false, IsolationLevel.Snapshot)]
    [InlineData(true, IsolationLevel.ReadCommitted)]
    [InlineData(false, IsolationLevel.Serializable)]
    public async Task EndAsync_TransactionOnlyRead_ShouldLeaveNoTraceAndRefuseSecondEndAsync(bool commit, IsolationLevel level)
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var reader = await coordinator.BeginAsync(level, CancellationToken.None);
        var view = reader.PinStatementSnapshot();
        table.ReadTotal(view.Snapshot).ShouldBe(AccountTable.Total);
        coordinator.GetOpenContexts().ShouldHaveSingleItem().ShouldBeSameAs(reader);

        // Act
        await EndAsync(coordinator, reader, commit);

        // Assert
        reader.State.ShouldBe(commit ? TransactionState.Committed : TransactionState.RolledBack);
        view.State.ShouldBe(reader.State);
        coordinator.GetOpenContexts().ShouldBeEmpty();
        coordinator.Manager.IsTracked(reader.Sequence.Value).ShouldBeFalse();
        coordinator.Manager.OldestActive.ShouldBeGreaterThan(reader.Sequence);
        reader.TryClaimEnd().ShouldBeFalse();
        reader.TryEnterApply().ShouldBeFalse();
        await Should.ThrowAsync<TransactionAbortedException>(async () => await EndAsync(coordinator, reader, commit: true));
        await Should.ThrowAsync<TransactionAbortedException>(async () => await EndAsync(coordinator, reader, commit: false));
        await Should.ThrowAsync<TransactionAbortedException>(async () =>
            await coordinator.ApplyStatementAsync(reader, _ => 0, CancellationToken.None));
        reader.State.ShouldBe(commit ? TransactionState.Committed : TransactionState.RolledBack);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Reader end: a canceled token, a statement view and a foreign manager leave the transaction active")]
    public async Task EndAsync_RefusedCall_ShouldLeaveReaderActiveAsync()
    {
        // Arrange
        using var table = new AccountTable();
        using var other = new AccountTable();
        await using var coordinator = table.Coordinator;
        await using var foreign = other.Coordinator;
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act and assert
        await Should.ThrowAsync<OperationCanceledException>(async () => await coordinator.CommitAsync(reader, canceled.Token));
        await Should.ThrowAsync<OperationCanceledException>(async () => await coordinator.RollbackAsync(reader, canceled.Token));
        await Should.ThrowAsync<TransactionAbortedException>(async () => await coordinator.CommitAsync(reader.PinStatementSnapshot(), CancellationToken.None));
        await Should.ThrowAsync<TransactionAbortedException>(async () => await foreign.CommitAsync(reader, CancellationToken.None));
        await Should.ThrowAsync<ArgumentNullException>(async () => await coordinator.Manager.CommitAsync(null!, CancellationToken.None));
        reader.State.ShouldBe(TransactionState.Active);
        coordinator.GetOpenContexts().ShouldHaveSingleItem().ShouldBeSameAs(reader);
        await coordinator.CommitAsync(reader, CancellationToken.None);
        reader.State.ShouldBe(TransactionState.Committed);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Reader end: disposal that waits for a running statement refuses the end of a reader and aborts it")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndAsync_DisposalRunning_ShouldRefuseAndLeaveReaderToDisposalAsync(bool commit)
    {
        // Arrange: disposal aborts in begin order, so it waits for the writer's statement first.
        using var table = new AccountTable();
        var coordinator = table.Coordinator;
        var writer = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        coordinator.Manager.EnterApply(writer);
        var disposal = coordinator.DisposeAsync().AsTask();

        // Act
        await Should.ThrowAsync<ObjectDisposedException>(async () => await EndAsync(coordinator, reader, commit));

        // Assert
        disposal.IsCompleted.ShouldBeFalse();
        reader.State.ShouldBe(TransactionState.Active);
        writer.ExitApply();
        await disposal.WaitAsync(TimeSpan.FromSeconds(30));
        reader.State.ShouldBe(TransactionState.Faulted);
        writer.State.ShouldBe(TransactionState.Faulted);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Reader end: locks held and requests queued by the transaction leave with it")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndAsync_ReaderHoldsAndAwaitsLocks_ShouldReleaseBothAsync(bool commit)
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var locks = coordinator.LockManager;
        var held = LockResource.Entry(5, 1);
        var queued = LockResource.Entry(5, 2);
        var holder = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        locks.TryAcquire(holder.Sequence, queued, LockMode.Exclusive).ShouldBeTrue();
        locks.TryAcquire(reader.Sequence, held, LockMode.Shared).ShouldBeTrue();
        var waiting = locks.AcquireAsync(reader.Sequence, queued, LockMode.Exclusive, CancellationToken.None).AsTask();
        waiting.IsCompleted.ShouldBeFalse();

        // Act
        await EndAsync(coordinator, reader, commit);

        // Assert
        await Should.ThrowAsync<TransactionAbortedException>(waiting.WaitAsync(TimeSpan.FromSeconds(30)));
        locks.MayOwn(reader.Sequence).ShouldBeFalse();
        locks.TryAcquire(holder.Sequence, held, LockMode.Exclusive).ShouldBeTrue();
        await coordinator.CommitAsync(holder, CancellationToken.None);
        locks.MayOwn(holder.Sequence).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Reader end: a savepoint makes the end complete the undo scopes")]
    public async Task CommitAsync_ReaderWithSavepoint_ShouldEndItsUndoScopesOnceAsync()
    {
        // Arrange
        using var storage = new UndoTestStorage();
        await using var coordinator = new TransactionCoordinator(storage, storage.Log, storage.Records);
        var ended = new List<TransactionContext>();
        storage.ScopeEnded = ended.Add;
        var plain = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var marked = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await coordinator.CreateSavepointAsync(marked, CancellationToken.None);

        // Act
        await coordinator.CommitAsync(plain, CancellationToken.None);
        await coordinator.CommitAsync(marked, CancellationToken.None);

        // Assert
        ended.ShouldHaveSingleItem().ShouldBeSameAs(marked);
        coordinator.GetOpenContexts().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Snapshots: a pin is no writer, so later snapshots leave it out while the prune bound keeps its floor")]
    public async Task BeginAsync_PinActive_ShouldLeavePinOutOfSnapshotsAndKeepItsFloorAsync()
    {
        // Arrange: the pin's snapshot has an older writer in flight.
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var writer = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var pin = await coordinator.BeginSnapshotPinAsync(CancellationToken.None);
        pin.Snapshot.Minimum.ShouldBe(writer.Sequence);
        pin.Snapshot.IsVisible(writer.Sequence).ShouldBeFalse();

        // Act
        await coordinator.CommitAsync(writer, CancellationToken.None);
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);

        // Assert
        reader.Snapshot.Minimum.ShouldBe(reader.Sequence);
        reader.Snapshot.IsVisible(writer.Sequence).ShouldBeTrue();
        coordinator.PruneBound.ShouldBe(writer.Sequence);
        coordinator.Manager.OldestActive.ShouldBe(pin.Sequence);
        coordinator.GetOpenContexts().ShouldBe([pin, reader], ignoreOrder: true);
        await coordinator.RollbackAsync(pin, CancellationToken.None);
        coordinator.PruneBound.ShouldBe(reader.Sequence);
        await coordinator.CommitAsync(reader, CancellationToken.None);
        coordinator.PruneBound.ShouldBeGreaterThan(reader.Sequence);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Snapshots: only a snapshot captured after a visibility marker ended sees its sequence")]
    public async Task BeginVisibilityMarkerAsync_SnapshotsAroundMarker_ShouldSeeItOnlyAfterItsEndAsync()
    {
        // Arrange: one statement captures before the marker, so the marker's begin has something to withdraw.
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var observer = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var before = observer.Snapshot;

        // Act
        var marker = await coordinator.BeginVisibilityMarkerAsync(CancellationToken.None);
        var during = observer.Snapshot;
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        coordinator.PruneBound.ShouldBeLessThanOrEqualTo(marker.Sequence);
        await coordinator.RollbackAsync(marker, CancellationToken.None);
        var after = observer.Snapshot;
        var later = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);

        // Assert
        before.IsVisible(marker.Sequence).ShouldBeFalse();
        during.IsVisible(marker.Sequence).ShouldBeFalse();
        reader.Snapshot.IsVisible(marker.Sequence).ShouldBeFalse();
        reader.Snapshot.Minimum.ShouldBe(observer.Sequence);
        after.IsVisible(marker.Sequence).ShouldBeTrue();
        later.Snapshot.IsVisible(marker.Sequence).ShouldBeTrue();
        coordinator.GetOpenContexts().ShouldBe([observer, reader, later], ignoreOrder: true);
        foreach (var context in new[] { observer, reader, later }) { await coordinator.CommitAsync(context, CancellationToken.None); }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Transactions] - Tracking: a transaction begun on the manager itself is not listed as open and bounds nothing after its end")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeginAsync_OnTheManagerItself_ShouldNotBeListedAndLeaveNothingAsync(bool commit)
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;

        // Act
        var context = await coordinator.Manager.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var listed = coordinator.GetOpenContexts();
        var bound = coordinator.PruneBound;
        await (commit
            ? coordinator.Manager.CommitAsync(context, CancellationToken.None)
            : coordinator.Manager.RollbackAsync(context, CancellationToken.None));

        // Assert
        listed.ShouldBeEmpty();
        bound.ShouldBe(context.Sequence);
        coordinator.GetOpenContexts().ShouldBeEmpty();
        coordinator.PruneBound.ShouldBeGreaterThan(context.Sequence);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Prune bound: a transaction the kernel ended keeps its snapshot's floor until the coordinator finished the end")]
    public async Task PruneBound_KernelEndedTheTransaction_ShouldKeepItsFloorUntilTheCoordinatorFinishedAsync()
    {
        // Arrange: the snapshot of the second writer has an older writer in flight.
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var older = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        var ended = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await coordinator.ApplyStatementAsync(ended, _ => 0, CancellationToken.None);
        await coordinator.CommitAsync(older, CancellationToken.None);

        // Act: the manager aborts it, as it does by itself after a failed end. A statement can still read through it.
        await coordinator.Manager.RollbackAsync(ended, CancellationToken.None);

        // Assert
        coordinator.GetOpenContexts().ShouldHaveSingleItem().ShouldBeSameAs(ended);
        coordinator.PruneBound.ShouldBe(older.Sequence);
        await Should.ThrowAsync<TransactionAbortedException>(async () => await coordinator.RollbackAsync(ended, CancellationToken.None));
        coordinator.GetOpenContexts().ShouldBeEmpty();
        coordinator.PruneBound.ShouldBeGreaterThan(ended.Sequence);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Prune bound: recovery lifts the idle bound above every earlier stamp")]
    public async Task PruneBound_AfterRecovery_ShouldStartAboveEveryEarlierStampAsync()
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var idle = coordinator.PruneBound;

        // Act
        coordinator.AnalyzeAndScrub(CancellationToken.None);
        var recovered = coordinator.PruneBound;
        var context = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);

        // Assert: seeding the accounts used sequences the manager never assigned.
        idle.ShouldBe(new TransactionSequence(1));
        recovered.ShouldBeGreaterThan(idle);
        context.Sequence.ShouldBeGreaterThan(recovered);
        coordinator.PruneBound.ShouldBe(context.Sequence);
        await coordinator.CommitAsync(context, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Snapshots: a capture follows every begin and end of a writer")]
    public async Task CaptureSnapshot_AfterEachBeginAndEnd_ShouldSeeTheChangeAsync()
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var observer = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
        observer.Snapshot.Minimum.ShouldBe(observer.Sequence);
        var active = new Dictionary<ulong, TransactionContext>();
        var ended = new List<TransactionSequence>();
        var random = new Random(11);

        for (int step = 0; step < 2_000; step++)
        {
            // Act
            if (active.Count == 0 || random.Next(100) < 50)
            {
                var begun = await coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
                active.Add(begun.Sequence.Value, begun);
            }
            else
            {
                var ending = active.ElementAt(random.Next(active.Count)).Value;
                await EndAsync(coordinator, ending, random.Next(2) == 0);
                active.Remove(ending.Sequence.Value);
                ended.Add(ending.Sequence);
            }

            // Assert: twice, because the second capture reads what the first published.
            for (int capture = 0; capture < 2; capture++)
            {
                var snapshot = observer.Snapshot;
                foreach (var context in active.Values) { snapshot.IsVisible(context.Sequence).ShouldBeFalse(); }
                foreach (var sequence in ended.TakeLast(20)) { snapshot.IsVisible(sequence).ShouldBeTrue(); }
                snapshot.IsVisible(observer.Sequence).ShouldBeTrue();
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Snapshots: a snapshot over unordered active sequences matches the plain definition")]
    public void IsVisible_RandomActiveSequences_ShouldMatchDefinition()
    {
        // Arrange
        var random = new Random(5);
        for (int round = 0; round < 200; round++)
        {
            var active = new HashSet<ulong>();
            for (int count = random.Next(40); count > 0; count--) { active.Add((ulong)random.Next(100, 200)); }
            var unordered = active.OrderBy(_ => random.Next()).Concat(active.Take(2)).Select(value => new TransactionSequence(value)).ToArray();
            var snapshot = new TransactionSnapshot(new TransactionSequence(150), new TransactionSequence(active.Count == 0 ? 200 : active.Min()),
                new TransactionSequence(200), unordered);

            // Act and assert
            for (ulong writer = 90; writer < 210; writer++)
            {
                bool expected = writer == 150 || (writer < 200 && !active.Contains(writer));
                snapshot.IsVisible(new TransactionSequence(writer)).ShouldBe(expected);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Identity: every handle of a transaction returns one identity, whoever reads it first")]
    public async Task Id_ReadThroughEveryHandle_ShouldBeOneIdentityAsync()
    {
        // Arrange
        using var table = new AccountTable();
        await using var coordinator = table.Coordinator;
        var seen = new HashSet<TransactionId>();

        for (int round = 0; round < 200; round++)
        {
            var pin = await coordinator.BeginSnapshotPinAsync(CancellationToken.None);
            var original = await coordinator.BeginAsync(IsolationLevel.ReadCommitted, CancellationToken.None);
            var view = original.PinStatementSnapshot();
            var replacement = coordinator.ReplaceIsolationLevel(original, IsolationLevel.Snapshot);
            TransactionContext[] handles = [original, view, replacement, replacement.PinStatementSnapshot()];
            var identities = new TransactionId[handles.Length];
            int waiting = handles.Length;

            // Act: the readers spin until all have arrived, so that their first reads meet.
            Parallel.For(0, handles.Length, new ParallelOptions { MaxDegreeOfParallelism = handles.Length }, index =>
            {
                long arrived = Stopwatch.GetTimestamp();
                Interlocked.Decrement(ref waiting);

                while (Volatile.Read(ref waiting) != 0 && Stopwatch.GetElapsedTime(arrived) < TimeSpan.FromMilliseconds(10))
                {
                    Thread.SpinWait(1);
                }

                identities[index] = handles[index].Id;
            });

            // Assert
            identities.Distinct().ShouldHaveSingleItem();
            seen.Add(identities[0]).ShouldBeTrue();
            seen.Add(pin.Id).ShouldBeTrue();
            await coordinator.CommitAsync(replacement, CancellationToken.None);
            original.Id.ShouldBe(identities[0]);
            await coordinator.RollbackAsync(pin, CancellationToken.None);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Transactions] - Locks: the owner counts follow every grant, wait, scope rollback and release")]
    public async Task MayOwn_RandomRequestsAndReleases_ShouldCoverEveryOwnerAndEndAtZeroAsync()
    {
        // Arrange: more owners than counts, so owners share them.
        var locks = new LockManager();
        var random = new Random(3);
        var waiting = new List<Task>();
        var resources = Enumerable.Range(0, 30).Select(index => LockResource.Entry(1, (ulong)index)).ToArray();
        var owners = Enumerable.Range(1, 150).Select(index => new TransactionSequence((ulong)index)).ToArray();

        for (int step = 0; step < 20_000; step++)
        {
            var owner = owners[random.Next(owners.Length)];
            var resource = resources[random.Next(resources.Length)];
            var mode = random.Next(4) == 0 ? LockMode.Exclusive : LockMode.Shared;

            // Act
            switch (random.Next(8))
            {
                case < 4:
                    if (locks.TryAcquire(owner, resource, mode)) { locks.MayOwn(owner).ShouldBeTrue(); }
                    break;
                case 4:
                    var request = locks.AcquireAsync(owner, resource, mode, CancellationToken.None).AsTask();
                    if (!request.IsCompleted) { locks.MayOwn(owner).ShouldBeTrue(); }
                    waiting.Add(request);
                    break;
                case 5:
                    var mark = locks.MarkStatement(owner);
                    locks.TryAcquire(owner, resource, mode);
                    locks.ReleaseSince(mark);
                    break;
                case 6:
                    var marker = new TransactionUndoMarker(default);
                    locks.CreateUndoMarker(owner, marker);
                    locks.TryAcquire(owner, resource, mode);
                    locks.RollbackToUndoMarker(owner, marker);
                    locks.ReleaseUndoMarkers(owner, anyMarkers: false);
                    break;
                default:
                    locks.ReleaseAll(owner);
                    break;
            }

            // Assert
            if (locks.HeldModes(owner, resource) != 0) { locks.MayOwn(owner).ShouldBeTrue(); }
        }

        foreach (var owner in owners) { locks.ReleaseAll(owner); }
        foreach (var owner in owners) { locks.MayOwn(owner).ShouldBeFalse(); }
        foreach (var request in waiting) { try { await request.WaitAsync(TimeSpan.FromSeconds(30)); } catch (TransactionAbortedException) { } }
    }

    private static ValueTask EndAsync(TransactionCoordinator coordinator, TransactionContext context, bool commit) => commit
        ? coordinator.CommitAsync(context, CancellationToken.None)
        : coordinator.RollbackAsync(context, CancellationToken.None);
}
