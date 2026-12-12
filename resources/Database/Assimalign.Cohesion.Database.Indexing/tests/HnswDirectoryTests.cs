using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswDirectoryTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: graph owners exclude other index structures in both directions")]
    public async Task CreateIndexAsync_OwnerSharedAcrossKinds_ShouldRefuseBeforeAllocating()
    {
        await using var harness = new IndexTestHarness();
        var (graphs, _) = await HnswTestModel.CreateAsync(harness);
        var postings = PostingIndexManager.Create(harness.IndexManager);
        const ulong postingOwner = 94;
        var seed = await harness.BeginAsync();
        await postings.CreateIndexAsync(seed, postingOwner, "terms");
        await harness.CommitAsync(seed);
        long pages = harness.Storage.PageManager.PageCount;
        var ddl = await harness.BeginAsync();

        await Should.ThrowAsync<IndexException>(async () =>
            await graphs.CreateIndexAsync(ddl, postingOwner, "vector", 1, VectorMetric.L2));
        await Should.ThrowAsync<IndexException>(async () =>
            await harness.IndexManager.CreateIndexAsync(ddl, HnswTestModel.Owner, new IndexDefinition("tree")));
        await Should.ThrowAsync<IndexException>(async () =>
            await postings.CreateIndexAsync(ddl, HnswTestModel.Owner, "terms"));

        harness.Storage.PageManager.PageCount.ShouldBe(pages);
        graphs.ExportRegistrations().Single().OwnerId.ShouldBe(HnswTestModel.Owner);
        postings.ExportRegistrations().Single().OwnerId.ShouldBe(postingOwner);
        await harness.RollbackAsync(ddl);
    }
}
