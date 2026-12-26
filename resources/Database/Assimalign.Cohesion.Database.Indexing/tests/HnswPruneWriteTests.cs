using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

// The walk that removes dead elements goes on while transactions insert, delete, replace and undo.
public sealed class HnswPruneWriteTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: the undo of the element that a walk would make its entry point starts it again")]
    public async Task UndoAsync_BestElementOfTheWalk_ShouldBeginAgain()
    {
        // Arrange: elements come until one stands higher than all that the walk has seen.
        await using var harness = new IndexTestHarness();
        var graph = await CreateAsync(harness, 40, reference => reference < 10);
        graph.Prune(new(21), default).IsCompleted.ShouldBeFalse();
        HnswUndo best;
        ulong next = 100;
        do
        {
            next.ShouldBeLessThan(10_000UL);
            best = await InsertAsync(harness, graph, next++, 30);
        } while (graph.Pages.ReadPrunePosition().Best != best.Element);

        // Act
        using (var undo = harness.Storage.BeginTransaction())
        {
            await graph.UndoAsync(undo, best);
            undo.Commit();
        }

        // Assert
        var position = graph.Pages.ReadPrunePosition();
        position.Started.ShouldBeFalse();
        position.Pending.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: an insert after the entry point was detached starts from a live element")]
    public async Task InsertAsync_EntryPointDetached_ShouldStartFromTheActiveChain()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var graph = await CreateAsync(harness, 40, _ => false);
        long head = graph.Pages.ReadHead().Entry;
        using (var bracket = harness.Storage.BeginTransaction())
        {
            await graph.DeleteAsync(bracket, PostingTestModel.View(20), graph.Pages.ReadState(head).Reference);
            bracket.Commit();
        }
        while (graph.Pages.ReadPrunePosition().Bridge == 0) { graph.Prune(new(21), default).IsCompleted.ShouldBeFalse(); }

        // Act
        await InsertAsync(harness, graph, 100, 30);

        // Assert
        graph.Pages.ReadPrunePosition().Bridge.ShouldBe(0);
        var entry = graph.Pages.ReadState(graph.Pages.ReadHead().Entry);
        entry.Tombstone.ShouldBeFalse();
        entry.Deleter.ShouldBe(0UL);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a grant ends after four searches for new links")]
    public async Task Prune_EveryListHasADeadLink_ShouldEndTheGrantEarly()
    {
        // Arrange: every second element is dead, and those need no search.
        await using var harness = new IndexTestHarness();
        var graph = await CreateAsync(harness, 200, reference => reference % 2 == 0);
        int visits = 0;
        int most = 0;
        graph.AfterPruneElementForTest = () => visits++;

        // Act
        bool completed = false;
        while (!completed)
        {
            bool repairs = graph.Pages.ReadPrunePosition().Phase == HnswPages.PrunePhase.Repair;
            visits = 0;
            completed = graph.Prune(new(21), default).IsCompleted;
            if (repairs) { most = Math.Max(most, visits); }
        }

        // Assert
        most.ShouldBeInRange(4, 9);
    }

    private static async Task<HnswIndex> CreateAsync(IndexTestHarness harness, ulong count, Func<ulong, bool> isDead)
    {
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        for (ulong reference = 0; reference < count; reference++) { await InsertAsync(harness, graph, reference, 10); }
        using var bracket = harness.Storage.BeginTransaction();
        for (ulong reference = 0; reference < count; reference++)
        {
            if (isDead(reference)) { await graph.DeleteAsync(bracket, PostingTestModel.View(20), reference); }
        }
        bracket.Commit();
        return graph;
    }

    private static async Task<HnswUndo> InsertAsync(IndexTestHarness harness, HnswIndex graph, ulong reference, ulong writer)
    {
        using var bracket = harness.Storage.BeginTransaction();
        var receipt = await graph.InsertAsync(bracket, PostingTestModel.View(writer), reference, HnswTestModel.Point((int)reference));
        bracket.Commit();
        return receipt;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: random writes between the grants leave no edge to a removed element")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Prune_RandomWritesBetweenGrants_ShouldKeepTheGraphWhole(int seed)
    {
        // Arrange: a low degree gives many layers.
        var random = new Random(seed);
        await using var harness = new IndexTestHarness();
        var manager = HnswIndexManager.Create(harness.IndexManager);
        var creator = await harness.BeginAsync();
        var graph = await manager.CreateIndexAsync(creator, HnswTestModel.Owner, HnswTestModel.Name, 1, VectorMetric.L2, m: 4, efConstruction: 8);
        await harness.CommitAsync(creator);
        var live = new HashSet<ulong>();
        var open = new List<Writer>();
        var walks = new HashSet<HnswPages.PrunePhase>();
        ulong next = 10;
        int completed = 0;

        for (int round = 0; round < 1_200; round++)
        {
            // Act: one transaction writes, and stays open for a while or ends.
            // The numbers of elements go up and down, so the graph is sometimes empty.
            var writer = open.Count != 0 && random.Next(3) == 0 ? open[random.Next(open.Count)] : new Writer(next++);
            if (!open.Contains(writer)) { open.Add(writer); }
            bool growing = round / 150 % 2 == 0;
            using (var bracket = harness.Storage.BeginTransaction())
            {
                for (int change = random.Next(4); change >= 0; change--) { await WriteAsync(bracket, writer, growing); }
                if (random.Next(8) == 0) { bracket.Rollback(); writer.ForgetStatement(live); }
                else { bracket.Commit(); writer.EndStatement(); }
            }
            if (random.Next(2) == 0 || open.Count > 3)
            {
                var ending = open[random.Next(open.Count)];
                open.Remove(ending);
                if (random.Next(3) == 0)
                {
                    using var undo = harness.Storage.BeginTransaction();
                    await ending.UndoAsync(graph, undo, live);
                    undo.Commit();
                }
            }
            for (int grant = random.Next(3); grant > 0; grant--)
            {
                ulong bound = open.Count == 0 ? next : open.Min(writer => writer.Sequence);
                if (graph.Prune(new(bound), default).IsCompleted) { completed++; }
                walks.Add(graph.Pages.ReadPrunePosition().Phase);
            }

            // Assert
            AssertWhole(graph, live);
        }

        // Act: every transaction ends, and two walks remove the rest.
        HnswTestModel.FinishPrune(graph, new(next));
        HnswTestModel.FinishPrune(graph, new(next));

        // Assert
        HnswTestModel.AssertRepaired(graph, live);
        walks.Count.ShouldBe(5);
        completed.ShouldBeGreaterThan(10);

        async Task WriteAsync(Storage.StorageTransaction bracket, Writer writer, bool growing)
        {
            // Only one open transaction may have changed a reference.
            ulong reference = (ulong)random.Next(120);
            if (open.Any(other => other != writer && other.Touched.Contains(reference))) { return; }
            var view = PostingTestModel.View(writer.Sequence);
            bool present = live.Contains(reference);
            if (present && (!growing || random.Next(3) == 0))
            {
                writer.Add(await graph.DeleteAsync(bracket, view, reference), reference, inserted: false);
                live.Remove(reference);
                present = false;
                if (random.Next(2) == 0) { return; }
            }
            if (!present && (growing || random.Next(4) == 0))
            {
                writer.Add(await graph.InsertAsync(bracket, view, reference, HnswTestModel.Point(random.Next(50))), reference, inserted: true);
                live.Add(reference);
            }
        }
    }

    // All live elements can be reached, and no element of the chain has an edge to a detached one.
    private static void AssertWhole(HnswIndex graph, HashSet<ulong> live)
    {
        var pages = graph.Pages;
        var detached = new HashSet<long>();
        for (long element = pages.ReadPrunePosition().Retired; element != 0;)
        {
            detached.Add(element).ShouldBeTrue();
            element = pages.ReadState(element).Newer;
        }

        var links = new long[2 * pages.M + 2];
        long newer = 0;
        for (long element = pages.ReadTail(); element != 0;)
        {
            var state = pages.WalkBack(element, newer);
            detached.Contains(element).ShouldBeFalse();
            for (int layer = pages.ReadLevel(element); layer >= 0; layer--)
            {
                int count = pages.ReadNeighbors(element, layer, links);
                for (int i = 0; i < count; i++)
                {
                    detached.Contains(links[i]).ShouldBeFalse();
                    pages.ReadState(links[i]);
                }
            }
            newer = element;
            element = state.Older;
        }

        var reached = HnswTestModel.Walk(graph).ToHashSet();
        foreach (ulong reference in live)
        {
            pages.ReadState(pages.ReadLatest(reference)).Reference.ShouldBe(reference);
            reached.Contains(reference).ShouldBeTrue();
        }
        graph.Search(PostingTestModel.View(), HnswTestModel.Point(25), 1_000, 1_000).Length.ShouldBe(live.Count);
    }

    // A transaction that has written and can still undo its statements.
    private sealed class Writer
    {
        private readonly List<(HnswUndo Undo, ulong Reference, bool Inserted)> _receipts = [];
        private int _ended;

        internal Writer(ulong sequence)
        {
            Sequence = sequence;
        }

        internal ulong Sequence { get; }
        internal HashSet<ulong> Touched { get; } = [];

        internal void Add(HnswUndo undo, ulong reference, bool inserted)
        {
            _receipts.Add((undo, reference, inserted));
            Touched.Add(reference);
        }

        internal void EndStatement() => _ended = _receipts.Count;

        // The bracket of the statement took its changes back.
        internal void ForgetStatement(HashSet<ulong> live)
        {
            for (int i = _receipts.Count - 1; i >= _ended; i--) { Revert(_receipts[i], live); }
            _receipts.RemoveRange(_ended, _receipts.Count - _ended);
        }

        internal async Task UndoAsync(HnswIndex graph, Storage.StorageTransaction bracket, HashSet<ulong> live)
        {
            for (int i = _receipts.Count - 1; i >= 0; i--)
            {
                await graph.UndoAsync(bracket, _receipts[i].Undo);
                Revert(_receipts[i], live);
            }
        }

        private static void Revert((HnswUndo Undo, ulong Reference, bool Inserted) receipt, HashSet<ulong> live)
        {
            if (receipt.Inserted) { live.Remove(receipt.Reference); }
            else { live.Add(receipt.Reference); }
        }
    }
}
