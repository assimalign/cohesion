using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class ExactVectorSearchTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: each metric agrees with a full scalar sort of clustered 128-dimensional vectors")]
    [InlineData(113, 512)]
    [InlineData(497, 20000)]
    [InlineData(987, 20000)]
    public async Task FindNearestAsync_ClusteredCandidates_ShouldMatchFullSort(int seed, int count)
    {
        var (query, candidates) = ClusteredVectorData.Create(seed, count);
        foreach (var metric in new[] { VectorMetric.L2, VectorMetric.Cosine, VectorMetric.InnerProduct, VectorMetric.L1 })
        {
            var expected = candidates.Select(candidate => new VectorMatch(candidate.EntryReference,
                    ScalarDistanceReference.Measure(metric, query, candidate.Vector)))
                .OrderBy(candidate => candidate.Distance).ThenBy(candidate => candidate.EntryReference)
                .Take(10).ToArray();

            var actual = await ExactVectorSearch.FindNearestAsync(metric, query, 10, candidates.ToAsyncEnumerable());

            actual.ToArray().ShouldBe(expected, $"metric={metric}, seed={seed}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: a tied cutoff uses unsigned entry reference order after every shuffle")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public async Task FindNearestAsync_ShuffledTies_ShouldReturnSmallestReferences(VectorMetric metric)
    {
        var vector = DatabaseVector.Create([1f, -2f]);
        var candidates = Enumerable.Range(0, 500)
            .Select(index => (EntryReference: index % 2 == 0 ? (ulong)index : ulong.MaxValue - (ulong)index, Vector: vector))
            .ToArray();
        ulong[] expected = candidates.Select(candidate => candidate.EntryReference).Order().Take(12).ToArray();
        foreach (int seed in new[] { 189, 432, 271 })
        {
            new Random(seed).Shuffle(candidates.AsSpan());
            var actual = await ExactVectorSearch.FindNearestAsync(metric, vector, expected.Length, candidates.ToAsyncEnumerable());

            actual.ToArray().Select(candidate => candidate.EntryReference).ToArray().ShouldBe(expected);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: k caps the results and a nonempty request enumerates the stream once")]
    [InlineData(0, 7, 0)] [InlineData(1, 7, 1)] [InlineData(7, 7, 7)] [InlineData(12, 7, 7)]
    [InlineData(int.MaxValue, 7, 7)] [InlineData(5, 0, 0)]
    public async Task FindNearestAsync_VaryingK_ShouldReadStreamOnceAndRespectBound(int k, int count, int expectedCount)
    {
        var vector = DatabaseVector.Create([3f]);
        var source = new VectorCandidateStream(vector, count, yieldAsynchronously: true);

        var actual = await ExactVectorSearch.FindNearestAsync(VectorMetric.L2, vector, k, source);

        actual.ToArray().ShouldBe(Enumerable.Range(0, expectedCount).Select(index => new VectorMatch((ulong)index, 0d)).ToArray());
        source.Enumerations.ShouldBe(k == 0 ? 0 : 1);
        source.Yielded.ShouldBe(k == 0 ? 0 : count);
        source.Disposed.ShouldBe(k > 0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: canceled enumeration stops between candidates and disposes the source")]
    public async Task FindNearestAsync_MidStreamCancellation_ShouldPreserveTokenAndDispose()
    {
        using var cancellation = new CancellationTokenSource();
        var vector = DatabaseVector.Create([1f]);
        var source = new VectorCandidateStream(vector, 20, cancellation, yieldAsynchronously: true);

        var failure = await Should.ThrowAsync<OperationCanceledException>(async () =>
            await ExactVectorSearch.FindNearestAsync(VectorMetric.L2, vector, 3, source, cancellation.Token));

        failure.CancellationToken.ShouldBe(cancellation.Token);
        source.Token.ShouldBe(cancellation.Token);
        source.Yielded.ShouldBe(5);
        source.Disposed.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: a mismatched candidate aborts the scan and releases its source")]
    public async Task FindNearestAsync_MismatchedDimension_ShouldStopAtInvalidCandidate()
    {
        var source = new VectorCandidateStream(DatabaseVector.Create([5f, 6f]), 10);

        var error = await Should.ThrowAsync<IndexException>(async () =>
            await ExactVectorSearch.FindNearestAsync(VectorMetric.L2, DatabaseVector.Create([5f]), 5, source));

        error.Message.ShouldStartWith("CK02005");
        source.Yielded.ShouldBe(1);
        source.Disposed.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: negative k fails before opening the stream")]
    public async Task FindNearestAsync_NegativeK_ShouldRefuseBeforeEnumeration()
    {
        var vector = DatabaseVector.Create([3f]);
        var source = new VectorCandidateStream(vector, 1);

        var error = await Should.ThrowAsync<ArgumentOutOfRangeException>(async () =>
            await ExactVectorSearch.FindNearestAsync(VectorMetric.L2, vector, -1, source));

        error.ParamName.ShouldBe("k");
        source.Enumerations.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: cosine zero vectors sort last by reference")]
    public async Task FindNearestAsync_ZeroCosineNorms_ShouldOrderInfiniteTiesByReference()
    {
        var nonzero = DatabaseVector.Create([2f]);
        var zero = DatabaseVector.Create([0f]);
        (ulong, DatabaseVector)[] candidates = [(11, zero), (12, nonzero), (8, zero)];

        var actual = await ExactVectorSearch.FindNearestAsync(VectorMetric.Cosine, nonzero, 3, candidates.ToAsyncEnumerable());

        actual.ToArray().ShouldBe(new VectorMatch[] { new(12, 0d), new(8, double.PositiveInfinity), new(11, double.PositiveInfinity) });
    }
}
