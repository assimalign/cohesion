using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswContractTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: complete small-graph searches have the exact order through a tie at k")]
    [InlineData(VectorMetric.L2, 1)]
    [InlineData(VectorMetric.Cosine, 2000)]
    [InlineData(VectorMetric.InnerProduct, 1)]
    [InlineData(VectorMetric.L1, 2000)]
    public async Task Search_TiedDistances_ShouldUseExactUnsignedReferenceOrder(VectorMetric metric, int dimension)
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness, dimension, metric);
        var equal = DatabaseVector.Create(new float[dimension]);
        ulong[] references = [ulong.MaxValue, 1234, 20, 1UL << 63, 0, 99, 1];
        var candidates = references.Select(reference => (EntryReference: reference, Vector: equal)).ToArray();
        var writer = await harness.BeginAsync();

        index.Search(writer.Snapshot, equal, 2).IsEmpty.ShouldBeTrue();
        for (int count = 1; count <= candidates.Length; count++)
        {
            await index.InsertAsync(writer, references[count - 1], equal);
            foreach (int k in new[] { 0, 1, 2, 3, candidates.Length + 2 })
            {
                var expected = await ExactVectorSearch.FindNearestAsync(metric, equal, k, candidates.Take(count).ToAsyncEnumerable());
                index.Search(writer.Snapshot, equal, k, 32).ToArray().ShouldBe(expected.ToArray());
            }
        }
        await harness.CommitAsync(writer);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: invalid definitions are refused before allocation")]
    [InlineData(0, VectorMetric.L2, 16, 64)]
    [InlineData(2001, VectorMetric.L2, 16, 64)]
    [InlineData(1, (VectorMetric)0, 16, 64)]
    [InlineData(1, VectorMetric.L2, 3, 64)]
    [InlineData(1, VectorMetric.L2, 17, 64)]
    [InlineData(1, VectorMetric.L2, 16, 15)]
    [InlineData(1, VectorMetric.L2, 16, 1025)]
    public async Task CreateIndexAsync_InvalidDefinition_ShouldRefuseWithoutAllocating(int dimension, VectorMetric metric, int m, int efConstruction)
    {
        await using var harness = new IndexTestHarness();
        var manager = HnswIndexManager.Create(harness.IndexManager);
        var ddl = await harness.BeginAsync();
        await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await manager.CreateIndexAsync(ddl, HnswTestModel.Owner, HnswTestModel.Name, dimension, metric, m, efConstruction));
        harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner).ShouldBe(0);
        await harness.RollbackAsync(ddl);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: search and mutation validate dimensions and search parameters on an empty graph")]
    public async Task Search_InvalidParameters_ShouldFailEvenOnEmptyGraph()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var writer = await harness.BeginAsync();
        var wrong = DatabaseVector.Create([1f, 2f]);
        var right = HnswTestModel.Point(3);
        Should.Throw<IndexException>(() => index.Search(writer.Snapshot, wrong, 10)).Message.ShouldStartWith("CK02005");
        (await Should.ThrowAsync<IndexException>(async () => await index.InsertAsync(writer, 3, wrong))).Message.ShouldStartWith("CK02005");
        Should.Throw<ArgumentOutOfRangeException>(() => index.Search(writer.Snapshot, right, -1));
        Should.Throw<ArgumentOutOfRangeException>(() => index.Search(writer.Snapshot, right, 1, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => index.Search(writer.Snapshot, right, 1, 4097));
        await harness.RollbackAsync(writer);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: clean reopen restores the search and retirement releases all owner pages")]
    public async Task DropIndexAsync_AfterReopen_ShouldReclaimWholeOwner()
    {
        var data = new CrashSimulationStream(true);
        var journal = new CrashSimulationStream();
        HnswIndexRegistration registration;
        var snapshot = PostingTestModel.View(10);
        var point = HnswTestModel.Point(5);
        await using (var original = new IndexTestHarness(data, journal))
        {
            original.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner).ShouldBe(0);
            var manager = HnswIndexManager.Create(original.IndexManager);
            var ddl = await original.BeginAsync();
            var index = await manager.CreateIndexAsync(ddl, HnswTestModel.Owner, HnswTestModel.Name, 1, VectorMetric.InnerProduct, 4, 19);
            await original.CommitAsync(ddl);
            using var bracket = original.Storage.BeginTransaction();
            for (ulong reference = 0; reference < 24; reference++) { await index.InsertAsync(bracket, snapshot, reference, point); }
            bracket.Commit();
            registration = manager.ExportRegistrations().Single();
            original.Storage.Checkpoint();
        }
        await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
        var directory = HnswIndexManager.Create(recovered.IndexManager, [registration]);
        directory.TryGetIndex(HnswTestModel.Owner, HnswTestModel.Name, out var reopened).ShouldBeTrue();
        reopened.Pages.Dimension.ShouldBe(1);
        reopened.Pages.M.ShouldBe(4);
        reopened.Pages.EfConstruction.ShouldBe(19);
        reopened.Pages.Metric.ShouldBe(VectorMetric.InnerProduct);
        reopened.Search(snapshot, point, 25).ToArray().ShouldBe(Enumerable.Range(0, 24).Select(i => new VectorMatch((ulong)i, -25d)));
        var drop = await recovered.BeginAsync();
        await directory.DropIndexAsync(drop, HnswTestModel.Owner, HnswTestModel.Name);
        await recovered.CommitAsync(drop);
        directory.ExportRegistrations().ShouldBeEmpty();
        while (recovered.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner) > 0)
        {
            IndexRetirement.TryFreePages(recovered.Storage, HnswTestModel.Owner, 4, CancellationToken.None, out int freed).ShouldBeTrue();
            freed.ShouldBeInRange(1, 4);
        }
        recovered.Storage.GetIndexOwners(0).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: an unknown root kind or version refuses attachment without writing")]
    [InlineData(0, 0)]
    [InlineData(4, 97)]
    [InlineData(4, 1)]
    public async Task EnsureFormat_UnknownRootKindOrVersion_ShouldRefuseBeforeAttachment(int offset, int expectedVersion)
    {
        await using var harness = new IndexTestHarness();
        var (manager, _) = await HnswTestModel.CreateAsync(harness);
        var registrations = manager.ExportRegistrations();
        using (var change = harness.Storage.BeginTransaction())
        {
            using (var handle = harness.Storage.OpenPageForWrite(change, registrations.Single().RootPageId))
            {
                handle.Page.AsBodySpan()[offset] = (byte)(offset == 0 ? 97 : expectedVersion);
                handle.MarkDirty();
            }
            change.Commit();
        }
        long before = harness.Storage.Journal.Length;
        var format = Should.Throw<IndexFormatException>(() => HnswIndexManager.EnsureFormat(harness.Storage, registrations));
        format.Message.ShouldStartWith("CK06101");
        format.SupportedVersion.ShouldBe(2);
        format.FoundVersion.ShouldBe(expectedVersion);
        var attach = Should.Throw<IndexFormatException>(() => HnswIndexManager.Create(harness.IndexManager, registrations));
        attach.FoundVersion.ShouldBe(expectedVersion);
        harness.Storage.Journal.Length.ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: cancellation between elements rolls back the in-flight build chunk")]
    public async Task InsertAsync_CancelDuringSecondBuildChunk_ShouldKeepOnlyFirstChunk()
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var snapshot = PostingTestModel.View(10);
        using var stop = new CancellationTokenSource();
        int published = 0;
        int inserted = 0;
        var failure = await Should.ThrowAsync<OperationCanceledException>(async () => await IndexBuildLoop.RunAsync(
            Enumerable.Range(0, 128), async (chunk, token) =>
            {
                using var bracket = harness.Storage.BeginTransaction();
                foreach (int reference in chunk)
                {
                    await index.InsertAsync(bracket, snapshot, (ulong)reference, HnswTestModel.Point(reference), token);
                    if (++inserted == 67) { stop.Cancel(); }
                }
                bracket.Commit();
            }, _ => { published++; return default; }, stop.Token));
        failure.CancellationToken.ShouldBe(stop.Token);
        inserted.ShouldBe(67);
        published.ShouldBe(0);
        HnswTestModel.Walk(index).ShouldBe(Enumerable.Range(0, 64).Select(i => (ulong)i));
    }
}
