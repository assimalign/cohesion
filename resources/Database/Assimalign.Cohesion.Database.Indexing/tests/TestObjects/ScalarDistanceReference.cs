using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

internal static class ScalarDistanceReference
{
    internal static double Measure(VectorMetric metric, DatabaseVector left, DatabaseVector right)
    {
        var totals = new double[4];
        var leftSquares = new double[4];
        var rightSquares = new double[4];
        for (int index = 0; index < left.Components.Length; index++)
        {
            int lane = index % 4;
            double a = left.Components[index];
            double b = right.Components[index];
            double delta = a - b;
            switch (metric)
            {
                case VectorMetric.L1:
                    totals[lane] += Math.Abs(delta);
                    break;
                case VectorMetric.L2:
                    totals[lane] += delta * delta;
                    break;
                case VectorMetric.InnerProduct:
                    totals[lane] += a * b;
                    break;
                case VectorMetric.Cosine:
                    totals[lane] += a * b;
                    leftSquares[lane] += a * a;
                    rightSquares[lane] += b * b;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(metric));
            }
        }

        double sum = Sum(totals);
        if (metric == VectorMetric.L2) { return Math.Sqrt(sum); }
        if (metric == VectorMetric.InnerProduct) { return -sum; }
        if (metric == VectorMetric.L1) { return sum; }
        double leftNorm = Sum(leftSquares);
        double rightNorm = Sum(rightSquares);
        if (leftNorm == 0 || rightNorm == 0) { return double.PositiveInfinity; }
        return 1 - Math.Clamp(sum / Math.Sqrt(leftNorm * rightNorm), -1, 1);
    }

    private static double Sum(double[] lanes) => ((lanes[0] + lanes[1]) + lanes[2]) + lanes[3];
}
