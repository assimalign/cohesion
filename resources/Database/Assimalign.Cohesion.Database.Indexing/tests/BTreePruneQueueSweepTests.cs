using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

// What the maintenance worker does for full-text and vector indexes, whose dead entries sit in no leaf.
[Collection(TimingCollection.Name)]
public sealed class BTreePruneQueueSweepTests
{
    private const int entries = 200;
    private const ulong writer = 10;
    private const ulong deleter = 20;

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: an index waits once a tenth of its entries is dead, and the runs remove them all")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_TenthOfTheEntriesDead_ShouldRemoveThem(bool vector)
    {
        // Arrange
        await using var state = await SweepState.CreateAsync(vector);
        int wakes = 0;
        state.Queue.Filled = () => wakes++;
        int due = (int)((state.Entries + 9) / 10);

        // Act: a snapshot can still read the last deleted entry.
        await state.DeleteAsync(0, due - 1);
        state.Queue.Count.ShouldBe(0);
        await state.DeleteAsync(due - 1, 1);
        state.Queue.Count.ShouldBe(1);
        state.Bound = deleter;

        // Assert
        state.Queue.HasWork.ShouldBeFalse();
        state.Queue.Run().ShouldBe(0);
        state.Queue.Count.ShouldBe(1);
        state.Dead.ShouldBe(due);
        wakes.ShouldBe(1);

        // Act
        state.Bound = deleter + 1;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(due, entries - due));
        state.Queue.Count.ShouldBe(0);
        wakes.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: entries that die behind a walk the purge pass has begun are removed too")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_PurgePassHasBegun_ShouldWalkAgain(bool vector)
    {
        // Arrange: the walk of the purge pass has left the first entries.
        await using var state = await SweepState.CreateAsync(vector);
        await state.DeleteAsync(0, 1);
        state.Bound = deleter + 1;
        for (int step = 0; step < 3; step++) { state.Structure.Prune(new(state.Bound), CancellationToken.None).Completed.ShouldBeFalse(); }

        // Act
        await state.DeleteAsync(1, entries / 2);
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(entries / 2 + 1, entries / 2 - 1));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a walk that began with an older bound does not end it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_PurgePassBeganWithAnOlderBound_ShouldWalkAgain(bool vector)
    {
        // Arrange: a newer transaction deleted the second half when the purge pass took its bound.
        await using var state = await SweepState.CreateAsync(vector);
        await state.DeleteAsync(0, entries / 4);
        await state.DeleteAsync(entries / 4, entries / 4, deleter + 5);
        for (int step = 0; step < 3; step++) { state.Structure.Prune(new(deleter + 1), CancellationToken.None).Completed.ShouldBeFalse(); }

        // Act
        state.Bound = deleter + 6;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(entries / 2, entries / 2));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a walk through a text index leaves the purge pass where it is")]
    public async Task Run_PurgePassHasBegun_ShouldNotMoveItInATextIndex()
    {
        // Arrange: the pass has left three terms, and the entries of later ones die.
        await using var state = await SweepState.CreateAsync(vector: false);
        for (int step = 0; step < 3; step++) { state.Structure.Prune(new(deleter + 1), CancellationToken.None).Completed.ShouldBeFalse(); }
        await state.DeleteAsync(entries / 2, entries / 4);
        state.Bound = deleter + 1;

        // Act
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        int left = StepsOfOnePass();
        StepsOfOnePass().ShouldBe(left + 3);

        int StepsOfOnePass()
        {
            int steps = 1;
            while (!state.Structure.Prune(new(deleter + 1), CancellationToken.None).Completed) { steps++; }
            return steps;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a walk goes on while the graph changes")]
    public async Task Run_GraphChangesDuringTheWalk_ShouldGoOn()
    {
        // Arrange
        await using var state = await SweepState.CreateAsync(vector: true);
        await state.DeleteAsync(0, entries / 4);
        state.Bound = deleter + 1;

        // Act: an insert and a delete come after every run.
        int runs = 0;
        for (; state.Queue.Count != 0; runs++)
        {
            runs.ShouldBeLessThan(20);
            state.Queue.Run();
            await state.InsertAsync(entries + runs, 1, deleter + 5);
            await state.DeleteAsync(entries / 4 + runs, 1, deleter + 5);
        }

        // Assert
        state.Dead.ShouldBe(runs);
        state.Bound = deleter + 6;
        HnswTestModel.FinishPrune(state.Vectors!, new(state.Bound));
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(entries / 4 + runs, 3 * entries / 4));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a vector index that has become small waits after few deletes")]
    public async Task DeleteAsync_SmallAfterASweep_ShouldCountTheElements()
    {
        // Arrange: the pages of the index stay, and an insert follows the walk.
        await using var state = await SweepState.CreateAsync(vector: true);
        await state.DeleteAsync(0, 161);
        state.Bound = deleter + 1;
        state.RunToEnd();
        await state.InsertAsync(entries, 1);

        // Act: a tenth of forty elements.
        await state.DeleteAsync(161, 3);
        state.Queue.Count.ShouldBe(0);
        await state.DeleteAsync(164, 1);

        // Assert
        state.Queue.Count.ShouldBe(1);
        state.RunToEnd();
        state.Dead.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: the count of a vector index follows its inserts and every walk")]
    public async Task DeleteAsync_InsertsAndASecondSweep_ShouldCountTheElements()
    {
        // Arrange: a hundred elements stay, and a hundred come.
        await using var state = await SweepState.CreateAsync(vector: true);
        await state.DeleteAsync(0, 100);
        state.Bound = deleter + 1;
        state.RunToEnd();
        await state.InsertAsync(entries, 100);

        // Act / Assert: a tenth of two hundred, and after the second walk a tenth of the rest.
        await state.DeleteAsync(100, 19);
        state.Queue.Count.ShouldBe(0);
        await state.DeleteAsync(119, 1);
        state.Queue.Count.ShouldBe(1);
        state.RunToEnd();
        await state.DeleteAsync(120, 17);
        state.Queue.Count.ShouldBe(0);
        await state.DeleteAsync(137, 1);
        state.Queue.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: entries of a text index that die behind the walk get another one")]
    public async Task Run_EntriesDieBehindTheWalk_ShouldWalkAgain()
    {
        // Arrange: more terms than one run walks.
        const int count = 10 * entries;
        await using var state = await SweepState.CreateAsync(vector: false);
        await state.InsertAsync(entries, count - entries);
        await state.DeleteAsync(0, count / 4);
        state.Bound = deleter + 1;
        state.Queue.Run();
        state.Queue.Count.ShouldBe(1);

        // Act
        await state.DeleteAsync(count / 4, count / 4, deleter + 5);
        state.Bound = deleter + 6;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(count / 2, count / 2));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a leaf that is ready does not start the walk of an index that is not")]
    public async Task Run_LeafBesideAPinnedIndex_ShouldNotWalk()
    {
        // Arrange: a snapshot still reads the deleted entries. The tree of the leaf is gone.
        await using var state = await SweepState.CreateAsync(vector: false);
        await state.DeleteAsync(0, entries / 2);
        state.Bound = deleter;
        state.Queue.Add(1, "tree", 1, new BTreeEntryOrder.Separator([1], BTreeTiebreaker.Entry, 1, 1, 0), 1);
        state.Queue.HasWork.ShouldBeTrue();

        // Act
        int steps = state.Queue.Run();

        // Assert
        steps.ShouldBe(0);
        state.Queue.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a walk whose bound is the newest deleter does not end the wait")]
    public async Task Run_PurgePassStoppedBelowTheNewestEntry_ShouldWalkAgain()
    {
        // Arrange: the last of the entries that make the index wait is newer than the others.
        await using var state = await SweepState.CreateAsync(vector: true);
        int due = (int)((state.Entries + 9) / 10);
        await state.DeleteAsync(0, due - 1);
        await state.DeleteAsync(due - 1, 1, deleter + 5);
        for (int step = 0; step < 3; step++) { state.Structure.Prune(new(deleter + 5), CancellationToken.None).Completed.ShouldBeFalse(); }

        // Act
        state.Bound = deleter + 6;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: vectors that die after the walk has counted them get another one")]
    public async Task Run_VectorsDieDuringTheWalk_ShouldRemoveThemNext()
    {
        // Arrange: the walk has visited every element once.
        await using var state = await SweepState.CreateAsync(vector: true);
        await state.DeleteAsync(0, entries / 4);
        state.Bound = deleter + 1;
        while (state.Vectors!.Pages.ReadPrunePosition().Phase == HnswPages.PrunePhase.Discover) { state.Structure.Prune(new(state.Bound), CancellationToken.None); }

        // Act
        await state.DeleteAsync(entries / 4, entries / 4, deleter + 5);
        state.RunToEnd();
        state.Dead.ShouldBe(entries / 4);
        state.Bound = deleter + 6;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(entries / 2, entries / 2));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: entries that die while an index waits make it wait again")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_MoreEntriesDie_ShouldWaitAgain(bool vector)
    {
        // Arrange
        await using var state = await SweepState.CreateAsync(vector);
        await state.DeleteAsync(0, entries / 4);
        await state.DeleteAsync(entries / 4, entries / 2, deleter + 5);

        // Act: only the first ones are out of every reader's sight.
        state.Bound = deleter + 1;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(entries / 2);
        state.Queue.Count.ShouldBe(1);

        // Act
        state.Bound = deleter + 6;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.Queue.Count.ShouldBe(0);
        state.AssertLive(Enumerable.Range(3 * entries / 4, entries / 4));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a vector whose insert is undone counts as dead")]
    public async Task UndoAsync_InsertedVectors_ShouldRequestASweep()
    {
        // Arrange
        await using var state = await SweepState.CreateAsync(vector: true);

        // Act
        await state.UndoInsertsAsync(entries, entries);
        state.Bound = writer + 1;
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.AssertLive(Enumerable.Range(0, entries));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a run divides its turns between leaves and an index")]
    public async Task Run_LeavesAndAnIndexWait_ShouldTakeTurns()
    {
        // Arrange: more leaves than one run visits, and an index that eight holds do not finish.
        await using var state = await SweepState.CreateAsync(vector: false);
        var setup = await state.Harness.BeginAsync();
        await state.Harness.IndexManager.CreateIndexAsync(setup, 1, new IndexDefinition("tree"));
        await state.Harness.CommitAsync(setup);
        for (int leaf = 0; leaf < 400; leaf++)
        {
            state.Queue.Add(1, "tree", leaf, new BTreeEntryOrder.Separator([1], BTreeTiebreaker.Entry, 1, 1, 0), 1);
        }
        await state.DeleteAsync(0, entries);
        state.Bound = deleter + 1;

        // Act
        int steps = state.Queue.Run();

        // Assert: eight holds of sixteen leaves and eight of sixteen steps.
        steps.ShouldBe(16 * 16);
        state.Queue.Count.ShouldBe(400 - 8 * 16 + 1);
        state.RunToEnd();
        state.Dead.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: an index with a page that another writer holds waits without a wake")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_HeldPage_ShouldWaitWithoutAnotherSignal(bool vector)
    {
        // Arrange: so few entries are dead that none is left to make the index wait a second time.
        await using var state = await SweepState.CreateAsync(vector);
        await state.DeleteAsync(0, (int)((state.Entries + 9) / 10));
        state.Bound = deleter + 1;
        int wakes = 0;
        state.Queue.Filled = () => wakes++;

        // Act
        using (var holder = state.Harness.Storage.BeginTransaction())
        {
            using (state.Harness.Storage.OpenPageForWrite(holder, state.Root)) { }
            state.BoundReads = 0;
            state.Queue.Run().ShouldBe(0);
            holder.Rollback();
        }

        // Assert: the run asks for a bound in each hold of the gate, and it took one hold.
        state.BoundReads.ShouldBeLessThan(4UL);
        state.Queue.Count.ShouldBe(1);
        wakes.ShouldBe(0);
        state.RunToEnd();
        state.Dead.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a dropped index leaves the queue")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_DroppedIndex_ShouldForgetIt(bool vector)
    {
        // Arrange
        await using var state = await SweepState.CreateAsync(vector);
        await state.DeleteAsync(0, entries / 2);
        state.Bound = deleter + 1;

        // Act
        await state.DropAsync();
        int steps = state.Queue.Run();

        // Assert
        steps.ShouldBe(0);
        state.Queue.Count.ShouldBe(0);
        state.Dead.ShouldBe(entries / 2);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: the counts of dropped indexes go")]
    public async Task Run_ManyDroppedIndexes_ShouldForgetTheirCounts()
    {
        // Arrange: too few entries died in each of them for a sweep.
        await using var state = await SweepState.CreateAsync(vector: false);
        for (ulong owner = 1_000; owner < 1_100; owner++) { state.Queue.AddDead(owner, "dropped", 1, 1_000); }
        await state.DeleteAsync(0, entries / 4);
        state.Bound = deleter + 1;
        state.Queue.CountedIndexes.ShouldBe(101);

        // Act
        state.RunToEnd();

        // Assert
        state.Queue.CountedIndexes.ShouldBe(1);
        state.Dead.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: entries that die before the first step do not need a second walk")]
    public async Task Run_MoreEntriesDieBeforeTheFirstStep_ShouldWalkOnce()
    {
        // Arrange: the index waits after the first tenth.
        await using var state = await SweepState.CreateAsync(vector: false);
        await state.DeleteAsync(0, entries / 2);
        state.Bound = deleter + 1;
        long passes = state.Postings!.CompletedPrunePasses;

        // Act
        state.RunToEnd();

        // Assert
        state.Dead.ShouldBe(0);
        state.Postings.CompletedPrunePasses.ShouldBe(passes + 1);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Sweep: a canceled step keeps its index in the queue, and a failed one does not")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_StepStops_ShouldKeepOnlyACanceledSweep(bool canceled)
    {
        // Arrange
        await using var state = await SweepState.CreateAsync(vector: true);
        await state.DeleteAsync(0, entries / 4);
        state.Bound = deleter + 1;
        using var cancellation = new CancellationTokenSource();
        int running = 0;
        state.Vectors!.AfterPruneElementForTest = () =>
        {
            running = state.Queue.Count;
            if (!canceled) { throw new InvalidOperationException("step"); }
            cancellation.Cancel();
        };

        // Act
        if (canceled) { Should.Throw<OperationCanceledException>(() => state.Queue.Run(cancellation.Token)); }
        else { Should.Throw<InvalidOperationException>(() => state.Queue.Run()).Message.ShouldBe("step"); }
        state.Vectors.AfterPruneElementForTest = null;

        // Assert: the index counts while a run is in it. A failed one waits again when more entries die.
        running.ShouldBe(1);
        state.Queue.Count.ShouldBe(canceled ? 1 : 0);
        await state.DeleteAsync(entries / 4, entries / 4);
        state.Queue.Count.ShouldBe(1);
        state.RunToEnd();
        state.Dead.ShouldBe(0);
    }

    private sealed class SweepState : IAsyncDisposable
    {
        private readonly PostingIndex? _postings;
        private readonly Func<TransactionContext, ValueTask> _drop;
        // The prune bound and how often it was read.
        private ulong[] _bound = [];

        private SweepState(IndexTestHarness harness, PostingIndex? postings, HnswIndex? vectors, Func<TransactionContext, ValueTask> drop)
        {
            Harness = harness;
            _postings = postings;
            Vectors = vectors;
            _drop = drop;
            Structure = harness.IndexManager.Structures.Find(Owner, Name)!;
        }

        internal IndexTestHarness Harness { get; }
        internal HnswIndex? Vectors { get; }
        internal PostingIndex? Postings => _postings;
        internal IndexStructure Structure { get; }
        internal BTreePruneQueue Queue => Harness.Queue!;
        internal ulong Bound { get => _bound[0]; set => _bound[0] = value; }
        internal ulong BoundReads { get => _bound[1]; set => _bound[1] = value; }
        internal PageId Root => (PageId)(_postings?.Registration.RootPageId ?? Vectors!.Registration.RootPageId);
        internal long Entries => _postings is null ? Vectors!.Pages.MaximumElementCount : entries;
        private ulong Owner => _postings is null ? HnswTestModel.Owner : PostingTestModel.Owner;
        private string Name => _postings is null ? HnswTestModel.Name : PostingTestModel.Name;

        // The entries that a delete marked and nothing removed yet.
        internal int Dead
        {
            get
            {
                if (_postings is not null) { return (int)_postings.GetCounters(PostingTestModel.Term(0).Term).EntryCount - _live.Count; }
                int count = 0;
                long newer = 0;
                for (long element = Vectors!.Pages.ReadTail(); element != 0;)
                {
                    var state = Vectors.Pages.WalkBack(element, newer);
                    if (state.Tombstone || state.Deleter != 0) { count++; }
                    newer = element;
                    element = state.Older;
                }
                return count;
            }
        }

        private readonly HashSet<int> _live = [];

        internal static async Task<SweepState> CreateAsync(bool vector)
        {
            ulong[] bound = [1, 0];
            var harness = new IndexTestHarness(queue: true, pruneBound: () =>
            {
                bound[1]++;
                return new(bound[0]);
            });
            SweepState state;
            if (vector)
            {
                var (manager, index) = await HnswTestModel.CreateAsync(harness);
                state = new SweepState(harness, null, index, context => manager.DropIndexAsync(context, HnswTestModel.Owner, HnswTestModel.Name));
            }
            else
            {
                var (manager, index) = await PostingTestModel.CreateAsync(harness);
                state = new SweepState(harness, index, null, context => manager.DropIndexAsync(context, PostingTestModel.Owner, PostingTestModel.Name));
            }
            state._bound = bound;
            await state.InsertAsync(0, entries);
            return state;
        }

        internal async Task InsertAsync(int first, int count, ulong transaction = writer)
        {
            using var bracket = Harness.Storage.BeginTransaction();
            foreach (int entry in Enumerable.Range(first, count))
            {
                if (_postings is not null) { await _postings.InsertAsync(bracket, PostingTestModel.View(transaction), (ulong)entry + 1, 1, Terms(entry)); }
                else { await Vectors!.InsertAsync(bracket, PostingTestModel.View(transaction), (ulong)entry + 1, HnswTestModel.Point(entry)); }
                _live.Add(entry);
            }
            bracket.Commit();
        }

        internal async Task UndoInsertsAsync(int first, int count)
        {
            using var bracket = Harness.Storage.BeginTransaction();
            foreach (int entry in Enumerable.Range(first, count))
            {
                var receipt = await Vectors!.InsertAsync(bracket, PostingTestModel.View(writer), (ulong)entry + 1, HnswTestModel.Point(entry));
                await Vectors.UndoAsync(bracket, receipt);
            }
            bracket.Commit();
        }

        internal async Task DeleteAsync(int first, int count, ulong transaction = deleter)
        {
            using var bracket = Harness.Storage.BeginTransaction();
            foreach (int entry in Enumerable.Range(first, count))
            {
                if (_postings is not null) { await _postings.DeleteAsync(bracket, PostingTestModel.View(transaction), (ulong)entry + 1, Terms(entry)); }
                else { await Vectors!.DeleteAsync(bracket, PostingTestModel.View(transaction), (ulong)entry + 1); }
                _live.Remove(entry);
            }
            bracket.Commit();
        }

        internal async Task DropAsync()
        {
            var context = await Harness.BeginAsync();
            await _drop(context);
            await Harness.CommitAsync(context);
        }

        internal void RunToEnd()
        {
            for (int run = 0; Queue.HasWork; run++)
            {
                run.ShouldBeLessThan(1_000);
                Queue.Run();
            }
        }

        internal void AssertLive(IEnumerable<int> expected)
        {
            if (_postings is null) { HnswTestModel.AssertRepaired(Vectors!, expected.Select(entry => (ulong)entry + 1)); return; }
            var live = expected.ToArray();
            _postings.GetCounters(PostingTestModel.Term(0).Term).EntryCount.ShouldBe(live.Length);
            _postings.EnumerateTerms(IndexKeyRange.All).Count().ShouldBe(live.SelectMany(Terms).Select(term => term.Term).Distinct().Count());
        }

        // A word of its own and one that every tenth entry shares.
        private static PostingTerm[] Terms(int entry) => [PostingTestModel.Term(entry % 10), PostingTestModel.Term(1_000 + entry)];

        public ValueTask DisposeAsync() => Harness.DisposeAsync();
    }
}
