using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

// The walk that removes dead elements goes on while transactions insert, delete, replace and undo.
public sealed class HnswPruneWriteTests
{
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
