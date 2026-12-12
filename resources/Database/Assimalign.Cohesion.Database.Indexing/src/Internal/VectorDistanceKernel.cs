using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Assimalign.Cohesion.Database.Indexing.Internal;

internal static partial class VectorDistanceKernel
{
    internal static void ValidateMetric(VectorMetric metric)
    {
        if (metric is < VectorMetric.L2 or > VectorMetric.L1)
        {
            throw new ArgumentOutOfRangeException(nameof(metric));
        }
    }

    internal static double Measure(VectorMetric metric, ReadOnlySpan<float> left, ReadOnlySpan<float> right, bool forceScalar)
    {
        ValidateMetric(metric);
        if (left.Length != right.Length)
        {
            throw new IndexException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.VectorDimensionMismatch, left.Length, right.Length));
        }

        Span<double> sums = stackalloc double[4];
        Span<double> leftSquares = stackalloc double[4];
        Span<double> rightSquares = stackalloc double[4];
        sums.Clear();
        leftSquares.Clear();
        rightSquares.Clear();

        int i = 0;
        if (!forceScalar && Vector128.IsHardwareAccelerated)
        {
            Vector128<double> low = default, high = default;
            Vector128<double> leftLow = default, leftHigh = default;
            Vector128<double> rightLow = default, rightHigh = default;
            for (; i <= left.Length - 4; i += 4)
            {
                var (aLow, aHigh) = Vector128.Widen(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(left), (nuint)i));
                var (bLow, bHigh) = Vector128.Widen(Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(right), (nuint)i));
                Accumulate(metric, aLow, bLow, ref low, ref leftLow, ref rightLow);
                Accumulate(metric, aHigh, bHigh, ref high, ref leftHigh, ref rightHigh);
            }
            low.CopyTo(sums);
            high.CopyTo(sums[2..]);
            leftLow.CopyTo(leftSquares);
            leftHigh.CopyTo(leftSquares[2..]);
            rightLow.CopyTo(rightSquares);
            rightHigh.CopyTo(rightSquares[2..]);
        }

        for (; i < left.Length; i++)
        {
            int lane = i & 3;
            double a = left[i], b = right[i];
            switch (metric)
            {
                case VectorMetric.L2:
                    double difference = a - b;
                    sums[lane] += difference * difference;
                    break;
                case VectorMetric.L1:
                    sums[lane] += Math.Abs(a - b);
                    break;
                default:
                    sums[lane] += a * b;
                    if (metric == VectorMetric.Cosine)
                    {
                        leftSquares[lane] += a * a;
                        rightSquares[lane] += b * b;
                    }
                    break;
            }
        }

        double sum = Reduce(sums);
        if (metric == VectorMetric.Cosine)
        {
            double normProduct = Reduce(leftSquares) * Reduce(rightSquares);
            return normProduct == 0 ? double.PositiveInfinity : 1d - Math.Clamp(sum / Math.Sqrt(normProduct), -1d, 1d);
        }
        return metric switch
        {
            VectorMetric.L2 => Math.Sqrt(sum),
            VectorMetric.InnerProduct => -sum,
            _ => sum,
        };
    }

    private static void Accumulate(VectorMetric metric, Vector128<double> a, Vector128<double> b,
        ref Vector128<double> sum, ref Vector128<double> leftSquares, ref Vector128<double> rightSquares)
    {
        switch (metric)
        {
            case VectorMetric.L2:
                var difference = a - b;
                sum += difference * difference;
                break;
            case VectorMetric.L1:
                sum += Vector128.Abs(a - b);
                break;
            default:
                sum += a * b;
                if (metric == VectorMetric.Cosine)
                {
                    leftSquares += a * a;
                    rightSquares += b * b;
                }
                break;
        }
    }

    private static double Reduce(ReadOnlySpan<double> lanes) => ((lanes[0] + lanes[1]) + lanes[2]) + lanes[3];
}
