using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class HnswDistanceTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Prepared HNSW distances preserve the scalar result with either operand norm cached")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public void Measure_PartiallyOrFullyPrepared_ShouldMatchScalarBits(VectorMetric metric)
    {
        var random = new Random(1627);
        foreach (int dimension in new[] { 1, 3, 4, 8, 31, 127, 128, 129, 2000 })
        {
            var zero = DatabaseVector.Create(new float[dimension]);
            foreach (var range in Enum.GetValues<VectorCoordinateData.CoordinateRange>())
            {
                var left = VectorCoordinateData.Generate(random, dimension, range);
                var right = VectorCoordinateData.Generate(random, dimension, range);
                Check(metric, left, right);
                Check(metric, right, left);
                Check(metric, left, zero);
                Check(metric, zero, zero);
            }
        }
    }

    private static void Check(VectorMetric metric, DatabaseVector left, DatabaseVector right)
    {
        long expected = BitConverter.DoubleToInt64Bits(ScalarDistanceReference.Measure(metric, left, right));
        var a = left.Components;
        var b = right.Components;
        double leftNorm = VectorDistance.SquaredNorm(a);
        double rightNorm = VectorDistance.SquaredNorm(b);
        BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, a, b)).ShouldBe(expected);
        BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, a, b, leftNorm, -1)).ShouldBe(expected);
        BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, a, b, -1, rightNorm)).ShouldBe(expected);
        BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, a, b, leftNorm, rightNorm)).ShouldBe(expected);
    }
}
