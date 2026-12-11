using System;
using System.Threading;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

[Collection(TimingCollection.Name)]
public sealed class VectorAllocationTests
{
    private readonly ITestOutputHelper _output;

    public VectorAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: repeated measurements allocate zero bytes")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public void Measure_RepeatedCalls_ShouldAllocateZeroBytes(VectorMetric metric)
    {
        var random = new Random(33);
        var left = VectorCoordinateData.Generate(random, 129);
        var right = VectorCoordinateData.Generate(random, 129);
        _ = VectorDistance.Measure(metric, left, right);

        double total = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int iteration = 0; iteration < 256; iteration++)
        {
            total += VectorDistance.Measure(metric, left, right);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBe(0L);
        double.IsFinite(total).ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Exact neighbors: allocation bound is independent of stream length and detects retaining every candidate")]
    [InlineData(false)] [InlineData(true)]
    public void FindNearestAsync_FixedK_ShouldDetectUnboundedRetention(bool retainAll)
    {
        const int k = 16;
        const long allocationLimit = 4096;
        var vector = DatabaseVector.Create([1f, 2f, 3f, 4f]);
        _ = MeasureAllocation(vector, k, 64, retainAll);
        long small = MeasureAllocation(vector, k, 128, retainAll);
        long large = MeasureAllocation(vector, k, 32768, retainAll);
        _output.WriteLine($"k={k}, retainAll={retainAll}, bytes(128)={small}, bytes(32768)={large}, limit={allocationLimit}");

        void AssertAllocation(long bytes) => bytes.ShouldBeLessThanOrEqualTo(allocationLimit, "candidate-independent allocation bound");
        if (retainAll)
        {
            Should.Throw<ShouldAssertException>(() => AssertAllocation(large)).Message.ShouldContain("candidate-independent allocation bound");
        }
        else
        {
            AssertAllocation(small);
            AssertAllocation(large);
        }
    }

    private static long MeasureAllocation(DatabaseVector vector, int k, int count, bool retainAll)
    {
        var source = new VectorCandidateStream(vector, count);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var pending = retainAll
            ? ExactVectorScan.FindNearestAsync(VectorMetric.L2, vector, k, source, CancellationToken.None, retainAllForTest: true)
            : ExactVectorSearch.FindNearestAsync(VectorMetric.L2, vector, k, source);
        bool completedSynchronously = pending.IsCompletedSuccessfully;
        var result = pending.GetAwaiter().GetResult();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        completedSynchronously.ShouldBeTrue();
        source.Yielded.ShouldBe(count);
        result.Length.ShouldBe(k);
        return allocated;
    }
}
