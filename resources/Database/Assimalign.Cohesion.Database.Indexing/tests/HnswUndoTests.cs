using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswUndoTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - HNSW: replaying an old receipt preserves a reissued statement by the same writer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoAsync_ReissuedMutationBySameWriter_ShouldIgnoreStaleReceipt(bool delete)
    {
        const ulong reference = 23;
        await using var harness = new IndexTestHarness();
        var (_, index) = await HnswTestModel.CreateAsync(harness);
        var writer = PostingTestModel.View(20);
        var query = HnswTestModel.Point(0);
        if (delete)
        {
            using var seed = harness.Storage.BeginTransaction();
            await index.InsertAsync(seed, PostingTestModel.View(10), reference, HnswTestModel.Point(3));
            seed.Commit();
        }
        double? initial = delete ? 3d : null;
        double? firstValue = delete ? null : 1d;
        int initialPages = harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner);
        var first = await ChangeAsync(1);
        if (delete)
        {
            // Reference 23 has level zero. Its first deletion stores its identity inline.
            harness.Storage.GetOwnerIndexPageCount(HnswTestModel.Owner).ShouldBe(initialPages);
        }
        Check(firstValue);

        await UndoAsync(first, commit: false);
        Check(firstValue);
        await UndoAsync(first, commit: true);
        Check(initial);
        await UndoAsync(first, commit: true);
        Check(initial);
        // The logical writer still owns its receipts. Maintenance must preserve
        // its identity even when a savepoint has already undone the first insert.
        (await harness.IndexManager.PruneAsync(new(20))).ShouldBe(0);
        var second = await ChangeAsync(2);
        await UndoAsync(first, commit: true);

        Check(delete ? null : 2d);
        await UndoAsync(second, commit: true);
        Check(initial);

        async Task<HnswUndo> ChangeAsync(float coordinate)
        {
            using var statement = harness.Storage.BeginTransaction();
            var receipt = delete
                ? await index.DeleteAsync(statement, writer, reference)
                : await index.InsertAsync(statement, writer, reference, HnswTestModel.Point(coordinate));
            statement.Commit();
            return receipt;
        }

        async Task UndoAsync(HnswUndo receipt, bool commit)
        {
            using var undo = harness.Storage.BeginTransaction();
            await index.UndoAsync(undo, receipt);
            if (commit) { undo.Commit(); }
            else { undo.Rollback(); }
        }

        void Check(double? distance)
        {
            (ulong, double)[] expected = distance.HasValue ? [(reference, distance.Value)] : [];
            index.Search(writer, query, 2, 8).ToArray().ShouldBe(expected);
        }
    }
}
