using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class TopKHeapTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - The vector heap breaks cutoff ties by unsigned reference")]
    public void Finish_TiedVectorDistances_ShouldKeepTheSmallerReference()
    {
        var heap = new TopKHeap<VectorMatch, VectorMatchComparer>(2);
        heap.Consider(new(ulong.MaxValue, 1));
        heap.Consider(new(2, -1));
        heap.Consider(new(1, 1));

        var matches = heap.Finish();

        matches.ToArray().ShouldBe(new VectorMatch[] { new(2, -1), new(1, 1) });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - A partial posting heap preserves recheck flags in rank order")]
    public void FinishArray_FewerPostingsThanRequested_ShouldReturnOnlyRankedMatches()
    {
        var heap = new TopKHeap<PostingMatch, PostingMatchComparer>(4);
        heap.Consider(new(1, 0.25f, true));
        heap.Consider(new(ulong.MaxValue, 0.5f, false));
        heap.Consider(new(2, 0.5f, true));

        var matches = heap.FinishArray();

        matches.ShouldBe(new PostingMatch[] { new(2, 0.5f, true), new(ulong.MaxValue, 0.5f, false), new(1, 0.25f, true) });
    }
}
