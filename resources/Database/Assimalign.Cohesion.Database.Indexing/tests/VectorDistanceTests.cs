using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Types;

using static Assimalign.Cohesion.Database.Indexing.Tests.VectorCoordinateData;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class VectorDistanceTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: four definitions agree with exact hand-computed examples")]
    [InlineData(VectorMetric.L2, 5d)]
    [InlineData(VectorMetric.L1, 7d)]
    [InlineData(VectorMetric.InnerProduct, -16d)]
    public void Measure_TwoCoordinates_ShouldMatchHandComputedValue(VectorMetric metric, double expected)
    {
        var left = DatabaseVector.Create([1f, 2f]);
        var right = DatabaseVector.Create([4f, 6f]);

        VectorDistance.Measure(metric, left, right).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Cosine: parallel, perpendicular, opposite and zero vectors have defined distances")]
    public void Measure_CosineDirections_ShouldReturnDefinedDistances()
    {
        var unit = DatabaseVector.Create([1f, 0f]);
        var zero = DatabaseVector.Create([0f, 0f]);

        VectorDistance.Measure(VectorMetric.Cosine, unit, DatabaseVector.Create([4f, 0f])).ShouldBe(0d);
        VectorDistance.Measure(VectorMetric.Cosine, unit, DatabaseVector.Create([0f, -2f])).ShouldBe(1d);
        VectorDistance.Measure(VectorMetric.Cosine, unit, DatabaseVector.Create([-8f, 0f])).ShouldBe(2d);
        VectorDistance.Measure(VectorMetric.Cosine, unit, zero).ShouldBe(double.PositiveInfinity);
        VectorDistance.Measure(VectorMetric.Cosine, zero, unit).ShouldBe(double.PositiveInfinity);
        VectorDistance.Measure(VectorMetric.Cosine, zero, zero).ShouldBe(double.PositiveInfinity);
        BitConverter.DoubleToInt64Bits(VectorDistance.Measure(VectorMetric.InnerProduct, unit, zero)).ShouldBe(long.MinValue);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: automatic and scalar kernels reproduce the four-lane reference bits in either argument order")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public void Measure_GeneratedVectors_ShouldReproduceScalarReferenceBits(VectorMetric metric)
    {
        int[] dimensions = [1, 2, 3, 4, 5, 6, 7, 8, 9, 15, 16, 17, 31, 32, 33, 63, 65, 127, 128, 129, 2000, 16000];
        foreach (int seed in new[] { 14, 19, 303 })
        {
            var random = new Random(seed);
            foreach (int dimension in dimensions)
            {
                var left = Generate(random, dimension);
                var right = Generate(random, dimension);
                long expectedBits = BitConverter.DoubleToInt64Bits(ScalarDistanceReference.Measure(metric, left, right));
                long actualBits = BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, left, right));
                long scalarBits = BitConverter.DoubleToInt64Bits(VectorDistanceKernel.Measure(metric, left.Components, right.Components, forceScalar: true));
                long reversedBits = BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, right, left));

                actualBits.ShouldBe(expectedBits, $"metric={metric}, seed={seed}, dimension={dimension}");
                scalarBits.ShouldBe(expectedBits);
                reversedBits.ShouldBe(expectedBits);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: seeded corpus bits are pinned across architectures")]
    public void Measure_SeededCorpus_ShouldMatchPinnedDigestAcrossArchitectures()
    {
        // To regenerate, run this test in Release on ARM64 and read the computed digest at the assertion.
        // Changing this pin changes the on-disk ranking contract.
        const string expectedDigest = "70E2E519620B9F60BB47B2D978EC7CDC6AC4674401B9863C19BCBFD0C7C715BE";
        int[] dimensions = [1, 3, 4, 5, 31, 127, 2000, 16000];
        CoordinateRange[] ranges = [CoordinateRange.MixedExponents, CoordinateRange.Subnormal, CoordinateRange.NearMaximum];
        VectorMetric[] metrics = [VectorMetric.L2, VectorMetric.Cosine, VectorMetric.InnerProduct, VectorMetric.L1];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> encoded = stackalloc byte[sizeof(long)];

        for (int seed = 1627; seed < 1639; seed++)
        {
            var random = new Random(seed);
            foreach (int dimension in dimensions)
            {
                foreach (var range in ranges)
                {
                    var left = Generate(random, dimension, range);
                    var right = Generate(random, dimension, range);
                    foreach (var metric in metrics)
                    {
                        long automatic = BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, left, right));
                        long scalar = BitConverter.DoubleToInt64Bits(VectorDistanceKernel.Measure(
                            metric, left.Components, right.Components, forceScalar: true));
                        automatic.ShouldBe(scalar, $"seed={seed}, dimension={dimension}, range={range}, metric={metric}");
                        BinaryPrimitives.WriteInt64LittleEndian(encoded, automatic);
                        hash.AppendData(encoded);
                    }
                }
            }
        }

        Convert.ToHexString(hash.GetHashAndReset()).ShouldBe(expectedDigest);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: rounded metric results have individually pinned bits across architectures")]
    // The Euclidean distances are sqrt(2) and sqrt(22).
    [InlineData(VectorMetric.L2, new float[] { 1, 1 }, new float[] { 0, 0 }, 0x3FF6_A09E_667F_3BCDL)]
    [InlineData(VectorMetric.L2, new float[] { 1, 2, 3, 4, 5 }, new float[] { 5, 2, 1, 3, 6 }, 0x4012_C2FC_5954_56A7L)]
    // The similarities 4/5 and 6/7 round before subtraction from one.
    [InlineData(VectorMetric.Cosine, new float[] { 2, 1 }, new float[] { 1, 2 }, 0x3FC9_9999_9999_9998L)]
    [InlineData(VectorMetric.Cosine, new float[] { 1, 2, 0, 1, 1 }, new float[] { 2, 1, 0, 1, 1 }, 0x3FC2_4924_9249_2494L)]
    // The exact negated dot products are -(2^53 + 1) and 2^54 - 5.
    [InlineData(VectorMetric.InnerProduct, new float[] { 134217728, 1 }, new float[] { 67108864, 1 }, unchecked((long)0xC340_0000_0000_0000UL))]
    [InlineData(VectorMetric.InnerProduct, new float[] { 134217728, 3, 1, 1, 0 }, new float[] { -134217728, 1, 1, 1, 1 }, 0x434F_FFFF_FFFF_FFFEL)]
    // The exact sums are 2^53 + 5 and 2^54 + 3. The first also distinguishes a sequential sum.
    [InlineData(VectorMetric.L1, new float[] { 9_007_199_254_740_992f, 1, 1, 1, 1, 1 }, new float[] { 0, 0, 0, 0, 0, 0 }, 0x4340_0000_0000_0002L)]
    [InlineData(VectorMetric.L1, new float[] { 18_014_398_509_481_984f, 3 }, new float[] { 0, 0 }, 0x4350_0000_0000_0001L)]
    public void Measure_RoundingSensitiveInputs_ShouldMatchPinnedBitsAcrossArchitectures(
        VectorMetric metric, float[] left, float[] right, long expectedBits)
    {
        double automatic = VectorDistance.Measure(metric, DatabaseVector.Create(left), DatabaseVector.Create(right));
        double scalar = VectorDistanceKernel.Measure(metric, left, right, forceScalar: true);
        BitConverter.DoubleToInt64Bits(automatic).ShouldBe(expectedBits);
        BitConverter.DoubleToInt64Bits(scalar).ShouldBe(expectedBits);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: opposing finite extremes and subnormals preserve the scalar result")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public void Measure_ExtremeCoordinates_ShouldRemainFinite(VectorMetric metric)
    {
        float[] components = new float[16000];
        Array.Fill(components, float.MaxValue);
        var largest = DatabaseVector.Create(components);
        Array.Fill(components, float.MinValue);
        var smallest = DatabaseVector.Create(components);
        var subnormal = DatabaseVector.Create([float.Epsilon]);
        var negativeSubnormal = DatabaseVector.Create([-float.Epsilon]);

        foreach (var (left, right) in new[] { (largest, smallest), (subnormal, negativeSubnormal) })
        {
            double expected = ScalarDistanceReference.Measure(metric, left, right);
            double actual = VectorDistance.Measure(metric, left, right);
            double.IsFinite(actual).ShouldBeTrue();
            BitConverter.DoubleToInt64Bits(actual).ShouldBe(BitConverter.DoubleToInt64Bits(expected));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: unequal dimensions refuse with the metric diagnostic")]
    [InlineData(VectorMetric.L2)]
    [InlineData(VectorMetric.Cosine)]
    [InlineData(VectorMetric.InnerProduct)]
    [InlineData(VectorMetric.L1)]
    public void Measure_UnequalDimensions_ShouldRefuse(VectorMetric metric)
    {
        var one = DatabaseVector.Create([1f]);
        var two = DatabaseVector.Create([1f, 2f]);

        Should.Throw<IndexException>(() => VectorDistance.Measure(metric, one, two)).Message.ShouldStartWith("CK02005");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Vector distances: undefined metric identifiers are refused")]
    public void Measure_UndefinedMetric_ShouldRefuse()
    {
        var vector = DatabaseVector.Create([1f]);

        Should.Throw<ArgumentOutOfRangeException>(() => VectorDistance.Measure((VectorMetric)0, vector, vector))
            .ParamName.ShouldBe("metric");
        Should.Throw<ArgumentOutOfRangeException>(() => VectorDistance.Measure((VectorMetric)255, vector, vector))
            .ParamName.ShouldBe("metric");
    }
}
