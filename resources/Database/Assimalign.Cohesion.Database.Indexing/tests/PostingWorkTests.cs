using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class PostingWorkTests
{
    private readonly ITestOutputHelper _output;

    public PostingWorkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Posting: a middle insert, delete and seek bound their page visits as a hot list grows another level")]
    public async Task InsertAsync_MiddleOfLongList_ShouldBoundMutationAndSeekPageVisits()
    {
        // The larger corpus has more than 336 leaf pages, the fanout of a branch.
        // Sparse even references leave a middle slot for a non-tail insertion.
        var small = await MeasureAsync(320);
        var large = await MeasureAsync(4800);

        _output.WriteLine($"Posting page opens (including document version pages): 320 refs insert/delete/seek {small}; 4,800 refs {large}.");
        small.Insert.ShouldBeInRange(1, 60);
        small.Delete.ShouldBeInRange(1, 60);
        small.Seek.ShouldBeInRange(1, 4);
        large.Insert.ShouldBeInRange(1, small.Insert + 24);
        large.Delete.ShouldBeInRange(1, small.Delete + 24);
        large.Seek.ShouldBeInRange(1, small.Seek + 2);
    }

    private static async Task<(int Insert, int Delete, int Seek)> MeasureAsync(int size)
    {
        await using var harness = new IndexTestHarness();
        var (_, index) = await PostingTestModel.CreateAsync(harness);
        var term = PostingTestModel.Term(1, new byte[520]);
        var writer = PostingTestModel.View(10);
        for (int start = 0; start < size; start += 160)
        {
            using var build = harness.Storage.BeginTransaction();
            for (int i = start; i < Math.Min(size, start + 160); i++)
            {
                await index.InsertAsync(build, writer, (ulong)i * 2, 7, [term]);
            }
            build.Commit();
        }
        var snapshot = PostingTestModel.View(20);
        ulong middle = (ulong)size;
        int visits = 0;
        index.PageVisitedForTest = () => visits++;
        try
        {
            using var change = harness.Storage.BeginTransaction();
            await index.InsertAsync(change, snapshot, middle + 1, 8, [term]);
            int inserted = visits;
            visits = 0;
            await index.DeleteAsync(change, snapshot, middle, [term]);
            int deleted = visits;
            visits = 0;
            await using var cursor = index.OpenCursor(snapshot, term.Term, middle);
            (await cursor.MoveNextAsync()).ShouldBeTrue();
            cursor.CurrentEntryReference.ShouldBe(middle + 1);
            int sought = visits;
            change.Commit();
            return (inserted, deleted, sought);
        }
        finally { index.PageVisitedForTest = null; }
    }
}
