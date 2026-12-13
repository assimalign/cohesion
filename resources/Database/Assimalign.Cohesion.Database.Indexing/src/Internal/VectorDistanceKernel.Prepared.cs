using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal static partial class VectorDistanceKernel
{
    // Each SIMD lane accumulates exactly the coordinates with that residue modulo four.
    // AVX converts four binary32 values to four binary64 values in a single instruction.
    // Partial groups and other instruction sets use the original four-lane kernel.
    internal static double MeasurePrepared(VectorMetric metric, ReadOnlySpan<float> left, ReadOnlySpan<float> right,
        double leftSquaredNorm, double rightSquaredNorm)
    {
        if (!Avx.IsSupported || left.Length != right.Length || (left.Length & 3) != 0)
        {
            if (metric == VectorMetric.Cosine && left.Length == right.Length &&
                (leftSquaredNorm >= 0 || rightSquaredNorm >= 0))
            {
                double dot = -Measure(VectorMetric.InnerProduct, left, right, forceScalar: false);
                if (leftSquaredNorm < 0) { leftSquaredNorm = SquaredNorm(left); }
                if (rightSquaredNorm < 0) { rightSquaredNorm = SquaredNorm(right); }
                return CosineDistance(dot, leftSquaredNorm, rightSquaredNorm);
            }
            return Measure(metric, left, right, forceScalar: false);
        }
        switch (metric)
        {
            case VectorMetric.L2:
                return Math.Sqrt(SumSquaredDifferences(left, right));
            case VectorMetric.InnerProduct:
                return -Dot(left, right);
            case VectorMetric.Cosine:
                if (leftSquaredNorm < 0 && rightSquaredNorm >= 0)
                {
                    return MeasureCosine(right, left, rightSquaredNorm, leftSquaredNorm);
                }
                return MeasureCosine(left, right, leftSquaredNorm, rightSquaredNorm);
            default:
                return Measure(metric, left, right, forceScalar: false);
        }
    }

    internal static double SquaredNorm(ReadOnlySpan<float> vector)
    {
        if (Avx.IsSupported && (vector.Length & 3) == 0) { return Dot(vector, vector); }
        // A norm is the positive dot product of a vector with itself.
        return -Measure(VectorMetric.InnerProduct, vector, vector, forceScalar: false);
    }

    private static double MeasureCosine(ReadOnlySpan<float> left, ReadOnlySpan<float> right,
        double leftSquaredNorm, double rightSquaredNorm)
    {
        if (leftSquaredNorm < 0) { leftSquaredNorm = SquaredNorm(left); }
        double dot;
        if (rightSquaredNorm < 0)
        {
            Vector256<double> products = default, squares = default;
            for (int i = 0; i < left.Length; i += 4)
            {
                var a = LoadFour(left, i);
                var b = LoadFour(right, i);
                products = Avx.Add(products, Avx.Multiply(a, b));
                squares = Avx.Add(squares, Avx.Multiply(b, b));
            }
            dot = ReduceFour(products);
            rightSquaredNorm = ReduceFour(squares);
        }
        else { dot = Dot(left, right); }
        return CosineDistance(dot, leftSquaredNorm, rightSquaredNorm);
    }

    private static double CosineDistance(double dot, double leftSquaredNorm, double rightSquaredNorm)
    {
        double normProduct = leftSquaredNorm * rightSquaredNorm;
        return normProduct == 0 ? double.PositiveInfinity : 1d - Math.Clamp(dot / Math.Sqrt(normProduct), -1d, 1d);
    }

    private static double SumSquaredDifferences(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        Vector256<double> sum = default;
        for (int i = 0; i < left.Length; i += 4)
        {
            var difference = Avx.Subtract(LoadFour(left, i), LoadFour(right, i));
            sum = Avx.Add(sum, Avx.Multiply(difference, difference));
        }
        return ReduceFour(sum);
    }

    private static double Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        Vector256<double> sum = default;
        for (int i = 0; i < left.Length; i += 4)
        {
            sum = Avx.Add(sum, Avx.Multiply(LoadFour(left, i), LoadFour(right, i)));
        }
        return ReduceFour(sum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> LoadFour(ReadOnlySpan<float> values, int i) =>
        Avx.ConvertToVector256Double(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(values), (nuint)i));

    private static double ReduceFour(Vector256<double> sum) =>
        ((sum.GetElement(0) + sum.GetElement(1)) + sum.GetElement(2)) + sum.GetElement(3);
}
