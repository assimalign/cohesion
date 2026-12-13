using System;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Indexing;

/// <summary>Measures distances between dense vectors for index and scan comparisons.</summary>
public static class VectorDistance
{
    // Page-backed operands stay inside their Storage pins.
    internal static double Measure(VectorMetric metric, ReadOnlySpan<float> left, ReadOnlySpan<float> right,
        double leftSquaredNorm = -1, double rightSquaredNorm = -1) =>
        VectorDistanceKernel.MeasurePrepared(metric, left, right, leftSquaredNorm, rightSquaredNorm);

    internal static double SquaredNorm(ReadOnlySpan<float> vector) => VectorDistanceKernel.SquaredNorm(vector);

    /// <summary>Measures the distance using four fixed binary64 accumulation lanes.</summary>
    /// <param name="metric">The distance definition.</param>
    /// <param name="left">The first vector.</param>
    /// <param name="right">The second vector.</param>
    /// <returns>The distance. Cosine distance is positive infinity when either vector has zero norm.</returns>
    /// <exception cref="ArgumentNullException">A vector is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The metric is unknown.</exception>
    /// <exception cref="IndexException">The vector dimensions differ (CK02005).</exception>
    public static double Measure(VectorMetric metric, DatabaseVector left, DatabaseVector right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return VectorDistanceKernel.Measure(metric, left.Components, right.Components, forceScalar: false);
    }
}
