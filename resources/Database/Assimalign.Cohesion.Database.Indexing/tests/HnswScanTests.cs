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
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswScanTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: batches match the complete exact ordering, including unsigned ties")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public async Task ReadBatchAsync_FullTraversal_ShouldMatchEveryExactPairInOrder(VectorMetric metric)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness, metric: metric);
        var query = HnswTestModel.Point(1);
        var candidates = Enumerable.Range(0, 67).Select(i =>
            (EntryReference: i % 2 == 0 ? ulong.MaxValue - (ulong)i : (ulong)i, Vector: HnswTestModel.Point(i % 9 - 4))).ToArray();
        var writer = await harness.BeginAsync();
        foreach (var candidate in candidates) { await graph.InsertAsync(writer, candidate.EntryReference, candidate.Vector); }
        await harness.CommitAsync(writer);
        var expected = await ExactVectorSearch.FindNearestAsync(metric, query, candidates.Length, candidates.ToAsyncEnumerable());

        await using var scan = graph.OpenScan(PostingTestModel.View(), query, maxVisits: 2048, efSearch: candidates.Length);
        var actual = new List<VectorMatch>();
        foreach (int size in new[] { 1, 7, 3, int.MaxValue })
        {
            var batch = await scan.ReadBatchAsync(size);
            actual.AddRange(batch.Span);
        }

        (await scan.ReadBatchAsync(1)).IsEmpty.ShouldBeTrue();
        scan.StoppedAtBound.ShouldBeFalse();
        scan.BaseVisited.ShouldBe(candidates.Length);
        scan.Visited.ShouldBe(scan.UpperVisited + scan.BaseVisited);
        actual.ShouldBe(expected.ToArray());
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: visit and array budgets stop before admitting the next new element")]
    [InlineData(3, 6400, 3)]
    [InlineData(100, 320, 5)]
    [InlineData(100, 63, 0)]
    public async Task OpenScan_InsufficientBudget_ShouldExposePartialTraversal(int visitBudget, int memoryBudget, int expected)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        var writer = await harness.BeginAsync();
        foreach (ulong reference in Enumerable.Range(0, 64).Select(i => (ulong)i)
            .Where(i => HnswGraph.AssignLevel(i, 16) == 0).Take(24))
        { await graph.InsertAsync(writer, reference, HnswTestModel.Point(reference)); }
        await harness.CommitAsync(writer);

        await using var scan = graph.OpenScan(PostingTestModel.View(), query, visitBudget, memoryBudget);
        var batch = await scan.ReadBatchAsync(int.MaxValue);

        // 32-byte row, two int buckets and two int heap indices, plus one
        // caller-owned VectorMatch slot per visit.
        HnswIndex.ScanBytesPerVisit.ShouldBe(64);
        scan.ReservedBytes.ShouldBe(64 * expected);
        scan.ReservedBytes.ShouldBeLessThanOrEqualTo(memoryBudget);
        scan.Visited.ShouldBe(expected);
        scan.StoppedAtBound.ShouldBeTrue();
        batch.Length.ShouldBe(expected);
        (await scan.ReadBatchAsync(1)).IsEmpty.ShouldBeTrue();

        await using var older = graph.OpenScan(PostingTestModel.View(next: 1), query, visitBudget, memoryBudget);
        older.Visited.ShouldBe(expected);
        older.StoppedAtBound.ShouldBeTrue();
        (await older.ReadBatchAsync(1)).IsEmpty.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: a scan keeps its visible versions across later commits, purge and reinsertion")]
    [InlineData(0.25f)]
    [InlineData(-20f)]
    public async Task ReadBatchAsync_RepairAndReferenceReuseBetweenBatches_ShouldKeepOpeningSnapshot(float replacementCoordinate)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        var seed = await harness.BeginAsync();
        for (ulong i = 0; i < 5; i++) { await graph.InsertAsync(seed, i, HnswTestModel.Point(i)); }
        await harness.CommitAsync(seed);
        long victimSlot = graph.Pages.ReadLatest(1);
        var oldDelete = await harness.BeginAsync();
        await graph.DeleteAsync(oldDelete, 1);
        await harness.CommitAsync(oldDelete);
        var pending = await harness.BeginAsync();
        await graph.InsertAsync(pending, 99, query);
        var reader = await harness.Manager.BeginAsync();
        var edges = new long[2 * graph.Pages.M + 2];
        long entry = graph.Pages.ReadHead().Entry;
        graph.Pages.ReadState(entry).Reference.ShouldBe(0UL);
        int degree = graph.Pages.ReadNeighbors(entry, 0, edges);
        edges.AsSpan(0, degree).ToArray().ShouldContain(victimSlot);
        await using var scan = graph.OpenScan(reader.Snapshot, query, efSearch: 1);
        var first = await scan.ReadBatchAsync(1);
        // The opening expanded just the entry and admitted every one of its
        // neighbors. The invisible victim is a pending physical routing position.
        scan.Steps.ShouldBe(1);
        scan.BaseVisited.ShouldBe(6);

        await harness.CommitAsync(pending);
        var change = await harness.BeginAsync();
        await graph.DeleteAsync(change, 2);
        await harness.CommitAsync(change);
        HnswTestModel.FinishPrune(graph, pending.Sequence).ShouldBe(1L);
        var replacement = await harness.BeginAsync();
        await graph.InsertAsync(replacement, 1, HnswTestModel.Point(replacementCoordinate));
        await graph.InsertAsync(replacement, 100, HnswTestModel.Point(0.125f));
        await harness.CommitAsync(replacement);
        graph.Pages.ReadLatest(1).ShouldBe(victimSlot);
        var rest = await DrainAsync(scan);

        first.ToArray().ShouldBe(new VectorMatch[] { new(0, 0) });
        rest.ShouldBe(new VectorMatch[] { new(2, 2), new(3, 3), new(4, 4) });
        (await scan.ReadBatchAsync(1)).IsEmpty.ShouldBeTrue();
        scan.StoppedAtBound.ShouldBeFalse();
        await harness.Manager.CommitAsync(reader);
        await using var current = graph.OpenScan(PostingTestModel.View(), query);
        (await DrainAsync(current)).ShouldBe(new VectorMatch[]
        {
            new(0, 0), new(99, 0), new(100, 0.125), new(3, 3), new(4, 4), new(1, Math.Abs(replacementCoordinate))
        }.OrderBy(item => item.Distance).ThenBy(item => item.EntryReference));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: opening and per-read cancellation release a scan and preserve prior batches")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadBatchAsync_CanceledToken_ShouldDisposeAndKeepOwnedBatch(bool cancelOpening)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        var writer = await harness.BeginAsync();
        await graph.InsertAsync(writer, 4, query);
        await harness.CommitAsync(writer);
        using var opening = new CancellationTokenSource();
        using var move = new CancellationTokenSource();
        await using var scan = graph.OpenScan(PostingTestModel.View(), query, cancellationToken: opening.Token);
        var owned = await scan.ReadBatchAsync(1);

        (cancelOpening ? opening : move).Cancel();
        await Should.ThrowAsync<OperationCanceledException>(async () => await scan.ReadBatchAsync(1, move.Token));
        await Should.ThrowAsync<ObjectDisposedException>(async () => await scan.ReadBatchAsync(1));
        await scan.DisposeAsync();

        owned.ToArray().ShouldBe(new VectorMatch[] { new(4, 0) });
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: removing the only pending route still reaches the snapshot-visible endpoint")]
    [InlineData(false, 100)]
    [InlineData(true, 100)]
    [InlineData(false, 4)]
    public async Task ReadBatchAsync_PurgeErasesOnlyPendingRoute_ShouldFindUnvisitedSurvivor(bool entireOpeningInvisible, int maxVisits)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        ulong last = entireOpeningInvisible ? 3UL : 2UL;
        var seed = await harness.BeginAsync();
        for (ulong i = 0; i <= last; i++) { await graph.InsertAsync(seed, i, HnswTestModel.Point(i)); }
        await harness.CommitAsync(seed);
        graph.Pages.ReadHead().Top.ShouldBe(0);
        using (var bracket = harness.Storage.BeginTransaction())
        {
            graph.Latch.EnterWrite();
            try
            {
                for (ulong i = 0; i <= last; i++) { graph.Pages.SetNeighbors(bracket, graph.Pages.ReadLatest(i), 0, []); }
                bracket.Commit();
            }
            finally { graph.Latch.ExitWrite(); }
        }
        ulong[] dead = entireOpeningInvisible ? [0, 1, 2] : [1];
        var oldSlots = dead.Select(graph.Pages.ReadLatest).Order().ToArray();
        var deleted = await harness.BeginAsync();
        foreach (ulong i in dead) { await graph.DeleteAsync(deleted, i); }
        await harness.CommitAsync(deleted);
        var reader = await harness.Manager.BeginAsync();
        await using var scan = graph.OpenScan(reader.Snapshot, query, maxVisits: maxVisits, efSearch: 1);
        if (!entireOpeningInvisible) { (await scan.ReadBatchAsync(1)).ToArray().ShouldBe(new VectorMatch[] { new(0, 0) }); }
        // Opening expands only zero, leaving one invisible position queued. The
        // live far endpoint has never been scored and is visible to this reader.
        scan.Steps.ShouldBe(1);
        scan.BaseVisited.ShouldBe(2);

        HnswTestModel.FinishPrune(graph, reader.Sequence).ShouldBe((long)dead.Length);
        var retry = await harness.BeginAsync();
        var newSlots = new List<long>();
        foreach (ulong i in dead) { newSlots.Add((await graph.InsertAsync(retry, i, HnswTestModel.Point(-40))).Element); }
        await harness.CommitAsync(retry);
        newSlots.Order().ShouldBe(oldSlots);

        var remaining = await DrainAsync(scan);
        if (maxVisits == 4)
        {
            // Opening scored two vertices, resumption scored the tail, and
            // re-expanding zero consumed the fourth unit before scoring last.
            remaining.ShouldBeEmpty();
            scan.StoppedAtBound.ShouldBeTrue();
            scan.Visited.ShouldBe(3);
            scan.RepairRevisits.ShouldBe(1);
        }
        else
        {
            remaining.ShouldBe(new VectorMatch[] { new(last, last) });
            scan.StoppedAtBound.ShouldBeFalse();
            if (!entireOpeningInvisible) { scan.RepairRevisits.ShouldBeGreaterThan(0); }
        }
        (scan.Visited + scan.RepairRevisits).ShouldBeLessThanOrEqualTo(maxVisits);
        await harness.Manager.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: an empty scan exhausts without a reservation and rejects invalid arguments")]
    public async Task OpenScan_EmptyGraph_ShouldValidateAndExhaust()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var snapshot = PostingTestModel.View();
        var query = HnswTestModel.Point(0);
        Should.Throw<ArgumentNullException>(() => graph.OpenScan(null!, query));
        Should.Throw<ArgumentNullException>(() => graph.OpenScan(snapshot, null!));
        Should.Throw<IndexException>(() => graph.OpenScan(snapshot, DatabaseVector.Create([1, 2])));
        Should.Throw<ArgumentOutOfRangeException>(() => graph.OpenScan(snapshot, query, maxVisits: 0));
        Should.Throw<ArgumentOutOfRangeException>(() => graph.OpenScan(snapshot, query, maxMemoryBytes: 0));
        Should.Throw<ArgumentOutOfRangeException>(() => graph.OpenScan(snapshot, query, efSearch: 0));
        Should.Throw<OperationCanceledException>(() => graph.OpenScan(snapshot, query, cancellationToken: new CancellationToken(true)));

        await using var scan = graph.OpenScan(snapshot, query, maxMemoryBytes: 1);
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () => await scan.ReadBatchAsync(0));

        (await scan.ReadBatchAsync(1)).IsEmpty.ShouldBeTrue();
        scan.StoppedAtBound.ShouldBeFalse();
        scan.ReservedBytes.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: upper-layer evaluations spend the same lifetime budget as base candidates")]
    public async Task OpenScan_VisitCapInUpperDescent_ShouldStopBeforeBaseTraversal()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        var seed = await harness.BeginAsync();
        await graph.InsertAsync(seed, 6, query);
        await graph.InsertAsync(seed, 29, HnswTestModel.Point(2));
        await harness.CommitAsync(seed);
        graph.Pages.ReadHead().Top.ShouldBeGreaterThan(0);

        await using var scan = graph.OpenScan(PostingTestModel.View(), query, maxVisits: 1);

        scan.UpperVisited.ShouldBe(1);
        scan.BaseVisited.ShouldBe(0);
        scan.StoppedAtBound.ShouldBeTrue();
        (await DrainAsync(scan)).ShouldBe(new VectorMatch[] { new(6, 0) });
        scan.Visited.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: opening matches ordinary search and later graph exploration requires another read")]
    public async Task ReadBatchAsync_OpeningTranche_ShouldMatchSearchAndResumeOnDemand()
    {
        const int ef = 8;
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness, 128);
        var (query, corpus) = ClusteredVectorData.Create(1627, 512);
        var seed = await harness.BeginAsync();
        foreach (var item in corpus) { await graph.InsertAsync(seed, item.EntryReference, item.Vector); }
        await harness.CommitAsync(seed);
        var snapshot = PostingTestModel.View();
        HnswWork ordinary = default;
        graph.WorkMeasuredForTest = work => ordinary = work;
        var expected = graph.Search(snapshot, query, ef, ef).ToArray();

        await using var scan = graph.OpenScan(snapshot, query, efSearch: ef);

        ordinary.Layers.ShouldBeGreaterThan(1);
        scan.UpperVisited.ShouldBeGreaterThan(0);
        scan.BaseVisited.ShouldBeInRange(1, 1 + (2 * graph.Pages.M + 2) * ef);
        scan.Visited.ShouldBe(ordinary.Visited);
        int opening = scan.Steps;
        int visits = scan.Visited;
        opening.ShouldBe(1);
        var first = await scan.ReadBatchAsync(2);
        var rest = await scan.ReadBatchAsync(ef - 2);
        first.ToArray().Concat(rest.ToArray()).ShouldBe(expected);
        scan.Steps.ShouldBe(opening);
        scan.Visited.ShouldBe(visits);
        scan.Yielded.ShouldBe(ef);
        (await scan.ReadBatchAsync(1)).IsEmpty.ShouldBeFalse();
        scan.Steps.ShouldBeGreaterThan(opening);
        scan.BaseVisited.ShouldBeGreaterThan(visits - scan.UpperVisited);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: strict scanning drops a late nearer neighbor behind the emitted watermark")]
    public async Task ReadBatchAsync_LateCloserPoint_ShouldKeepStrictOrderAndCountTheDrop()
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        int[] coordinates = [0, 40, 60, 1];
        var writer = await harness.BeginAsync();
        for (int i = 0; i < coordinates.Length; i++)
        { await graph.InsertAsync(writer, (ulong)i, HnswTestModel.Point(coordinates[i])); }
        await harness.CommitAsync(writer);
        // Expose the near endpoint only through the far end of the backbone.
        // A breadth-one step can then emit 40 before seeing distance 1.
        using (var bracket = harness.Storage.BeginTransaction())
        {
            graph.Latch.EnterWrite();
            try
            {
                for (ulong i = 0; i < (ulong)coordinates.Length; i++)
                { graph.Pages.SetNeighbors(bracket, graph.Pages.ReadLatest(i), 0, []); }
            }
            finally { graph.Latch.ExitWrite(); }
            bracket.Commit();
        }

        await using var scan = graph.OpenScan(PostingTestModel.View(), query, efSearch: 1);
        var actual = await DrainAsync(scan);

        actual.ShouldBe(new VectorMatch[] { new(0, 0), new(1, 40), new(2, 60) });
        scan.LateDrops.ShouldBe(1);
        scan.Yielded.ShouldBe(3);
        scan.Visited.ShouldBe(coordinates.Length);
        scan.StoppedAtBound.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: retrying the same writer and reference at the rolled-back address cannot revive a retained candidate")]
    [InlineData(1f)]
    [InlineData(5f)]
    [InlineData(50f)]
    public async Task ReadBatchAsync_RolledBackAndReissuedSlot_ShouldDiscardOriginalCandidate(float newCoordinate)
    {
        await using var harness = new IndexTestHarness();
        var (_, graph) = await HnswTestModel.CreateAsync(harness);
        var query = HnswTestModel.Point(0);
        var seed = await harness.BeginAsync();
        await graph.InsertAsync(seed, 6, query);
        await graph.InsertAsync(seed, 1, HnswTestModel.Point(20));
        await harness.CommitAsync(seed);
        var writer = await harness.Manager.BeginAsync();
        var reader = await harness.Manager.BeginAsync();
        using var attempt = harness.Storage.BeginTransaction();
        var added = await graph.InsertAsync(attempt, writer.Snapshot, 2, HnswTestModel.Point(5));
        // The pinned reader can route through this writer's provisional insert.
        // It sees only the committed entry and the other committed reference.
        await using var scan = graph.OpenScan(reader.Snapshot, query, efSearch: 1);
        (await scan.ReadBatchAsync(1)).ToArray().ShouldBe(new VectorMatch[] { new(6, 0) });
        scan.Steps.ShouldBe(1);
        scan.BaseVisited.ShouldBe(3);
        attempt.Rollback();
        var secondDirectory = HnswIndexManager.Create(BTreeIndexManager.Create(harness.IndexManager.Options), [graph.Registration]);
        secondDirectory.TryGetIndex(HnswTestModel.Owner, HnswTestModel.Name, out var secondHandle).ShouldBeTrue();
        using (var retry = harness.Storage.BeginTransaction())
        {
            var replacement = await secondHandle.InsertAsync(retry, writer.Snapshot, 2, HnswTestModel.Point(newCoordinate));
            replacement.Element.ShouldBe(added.Element);
            var witness = await secondHandle.InsertAsync(retry, writer.Snapshot, 3, HnswTestModel.Point(70));
            // In the resumed base walk, the only incoming edge to the new
            // witness is the reissued slot's backbone edge. Following that edge
            // would count an extra visit even though both versions are invisible.
            secondHandle.Latch.EnterWrite();
            try
            {
                foreach (ulong reference in new ulong[] { 6, 1, 2, 3 })
                { secondHandle.Pages.SetNeighbors(retry, secondHandle.Pages.ReadLatest(reference), 0, []); }
                secondHandle.Pages.ReadState(replacement.Element).Newer.ShouldBe(witness.Element);
                secondHandle.Pages.ReadState(witness.Element).Older.ShouldBe(replacement.Element);
            }
            finally { secondHandle.Latch.ExitWrite(); }
            retry.Commit();
        }

        var resumed = await scan.ReadBatchAsync(1);

        resumed.ToArray().ShouldBe(new VectorMatch[] { new(1, 20) });
        // Check this first resumed step: subsequent exploration of a fresh edge
        // from reference one may legitimately remeasure the replacement.
        scan.BaseVisited.ShouldBe(3);
        (await DrainAsync(scan)).ShouldBeEmpty();
        graph.Search(writer.Snapshot, query, 4).ToArray().ShouldContain(new VectorMatch(2, newCoordinate));
        await harness.Manager.CommitAsync(reader);
        await harness.Manager.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: resume distinguishes a rollback vacancy from a damaged page at a queued address")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadBatchAsync_PhysicalRollbackOfNewElementPage_ShouldSkipOnlyValidVacancies(bool damagePage)
    {
        // Arrange and act
        await using var harness = new IndexTestHarness();
        var (graph, reader, queued, element) = await QueueRolledBackPageAsync(harness);
        await using var scan = queued;

        // Assert
        if (damagePage)
        {
            // Reuse the released address for a malformed page of this graph.
            using var damage = harness.Storage.BeginTransaction();
            using (var pin = harness.Storage.AllocatePageForWrite(damage, PageType.Index, HnswTestModel.Owner))
            {
                pin.Id.Value.ShouldBe(element);
                pin.Page.AsBodySpan()[3] = 1;
                pin.MarkDirty();
            }
            damage.Commit();
            var failure = await Should.ThrowAsync<IndexCorruptionException>(async () => await DrainAsync(scan));
            failure.PageId.ShouldBe(element);

            // An invalid owner on a fresh edge is still corruption, even though
            // a scan may skip a previously queued address after reassignment.
            await AssertFreshForeignLinkFailsAsync(harness, graph, reader);
        }
        else { (await DrainAsync(scan)).ShouldBe(new VectorMatch[] { new(1, 20) }); }
        await harness.Manager.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: resume skips a queued page now held by a different owner")]
    public async Task ReadBatchAsync_ReassignedElementPage_ShouldSkipForeignOwner()
    {
        // Arrange
        await using var harness = new IndexTestHarness();
        var (_, reader, queued, element) = await QueueRolledBackPageAsync(harness);
        await using var scan = queued;
        using (var other = harness.Storage.BeginTransaction())
        {
            using (var pin = harness.Storage.AllocatePageForWrite(other, PageType.Index, HnswTestModel.Owner + 1))
            {
                pin.Id.Value.ShouldBe(element);
                pin.Page.AsBodySpan().Fill(0xff);
                pin.MarkDirty();
            }
            other.Commit();
        }

        // Act
        var rest = await DrainAsync(scan);

        // Assert
        rest.ShouldBe(new VectorMatch[] { new(1, 20) });
        await harness.Manager.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: resume skips a queued page this index reused as a reference dictionary node")]
    public async Task ReadBatchAsync_ElementPageReusedAsDictionaryNode_ShouldSkipCandidate()
    {
        // Arrange. The same owner takes the returned address for a B+Tree node,
        // as the graph's reference dictionary does when it grows.
        await using var harness = new IndexTestHarness();
        var (_, reader, queued, element) = await QueueRolledBackPageAsync(harness);
        await using var scan = queued;
        using (var growth = harness.Storage.BeginTransaction())
        {
            using (var pin = harness.Storage.AllocatePageForWrite(growth, PageType.Index, HnswTestModel.Owner))
            {
                pin.Id.Value.ShouldBe(element);
                BTreeNode.Initialize(pin.Page.AsBodySpan(), BTreeNode.LeafKind);
                pin.MarkDirty();
            }
            growth.Commit();
        }

        // Act
        var rest = await DrainAsync(scan);

        // Assert
        rest.ShouldBe(new VectorMatch[] { new(1, 20) });
        await harness.Manager.CommitAsync(reader);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: resume never expands the new occupant of a returned page as the old candidate")]
    public async Task ReadBatchAsync_ReissuedElementPage_ShouldDiscardOldCandidate()
    {
        // Arrange. Each page has one element slot at this dimension.
        await using var harness = new IndexTestHarness();
        var (graph, reader, queued, element) = await QueueRolledBackPageAsync(harness);
        await using var scan = queued;
        var values = new float[2000];
        values[0] = 50;
        var replacement = await harness.BeginAsync();
        var current = await graph.InsertAsync(replacement, 3, DatabaseVector.Create(values));
        current.Element.ShouldBe(element);
        values[0] = 70;
        var witness = await graph.InsertAsync(replacement, 4, DatabaseVector.Create(values));
        graph.Latch.EnterWrite();
        try
        {
            // Expanding the reissued address would visit its new successor.
            graph.Pages.ReadState(current.Element).Newer.ShouldBe(witness.Element);
            graph.Pages.ReadState(current.Element).Reference.ShouldBe(3UL);
        }
        finally { graph.Latch.ExitWrite(); }
        await harness.CommitAsync(replacement);

        // Act
        var resumed = await scan.ReadBatchAsync(1);

        // Assert before a fresh edge can legitimately discover the replacement.
        resumed.ToArray().ShouldBe(new VectorMatch[] { new(1, 20) });
        scan.BaseVisited.ShouldBe(3);
        (await DrainAsync(scan)).ShouldBeEmpty();
        await harness.Manager.CommitAsync(reader);
    }

    private static async Task<(HnswIndex Graph, TransactionContext Reader, HnswScan Scan, long Element)> QueueRolledBackPageAsync(
        IndexTestHarness harness)
    {
        var (_, graph) = await HnswTestModel.CreateAsync(harness, 2000);
        var query = DatabaseVector.Create(new float[2000]);
        var values = new float[2000];
        var seed = await harness.BeginAsync();
        await graph.InsertAsync(seed, 6, query);
        values[0] = 20;
        await graph.InsertAsync(seed, 1, DatabaseVector.Create(values));
        await harness.CommitAsync(seed);
        var change = await harness.BeginAsync();
        values[0] = 5;
        var unseen = await graph.InsertAsync(change, 2, DatabaseVector.Create(values));
        var reader = await harness.Manager.BeginAsync();
        var scan = graph.OpenScan(reader.Snapshot, query, efSearch: 1);
        (await scan.ReadBatchAsync(1)).ToArray().ShouldBe(new VectorMatch[] { new(6, 0) });
        scan.BaseVisited.ShouldBe(3);

        await harness.RollbackAsync(change);

        harness.Storage.FreeSpaceMap.IsAllocated(unseen.Element).ShouldBeFalse();
        return (graph, reader, scan, unseen.Element);
    }

    private static async Task AssertFreshForeignLinkFailsAsync(IndexTestHarness harness, HnswIndex graph, TransactionContext reader)
    {
        using var damage = harness.Storage.BeginTransaction();
        long foreign;
        graph.Latch.EnterWrite();
        try
        {
            long entry = graph.Pages.ReadHead().Entry;
            using var source = harness.Storage.PageManager.GetPage(entry);
            using var target = harness.Storage.AllocatePageForWrite(damage, PageType.Index, HnswTestModel.Owner + 1);
            foreign = target.Id.Value;
            source.Page.AsBodySpan().CopyTo(target.Page.AsBodySpan());
            target.MarkDirty();
            graph.Pages.SetNeighbors(damage, entry, 0, [foreign]);
        }
        finally { graph.Latch.ExitWrite(); }
        var failure = await Should.ThrowAsync<IndexCorruptionException>(async () =>
        {
            await using var fresh = graph.OpenScan(reader.Snapshot, DatabaseVector.Create(new float[2000]), efSearch: 1);
            await DrainAsync(fresh);
        });
        failure.PageId.ShouldBe(foreign);
    }

    private static async Task<List<VectorMatch>> DrainAsync(HnswScan scan)
    {
        var result = new List<VectorMatch>();
        while (true)
        {
            var batch = await scan.ReadBatchAsync(8);
            if (batch.IsEmpty) { return result; }
            result.AddRange(batch.Span);
        }
    }
}
