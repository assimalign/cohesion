using System;
using System.Globalization;

using ErrorMessages = Assimalign.Cohesion.Fabric.Authoring.ErrorMessages;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Specifies a fixed instance count or an inclusive range.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record Scale
{
    private Scale(int min, int max)
    {
        Min = min;
        Max = max;
    }

    /// <summary>
    /// Gets the minimum number of instances.
    /// </summary>
    public int Min { get; }
    /// <summary>
    /// Gets the maximum number of instances.
    /// </summary>
    public int Max { get; }

    /// <summary>
    /// Creates an inclusive range of instance counts.
    /// </summary>
    /// <param name="min">The inclusive minimum number of instances.</param>
    /// <param name="max">The inclusive maximum number of instances.</param>
    /// <returns>The configured instance range.</returns>
    /// <exception cref="ArgumentException">The counts do not form a positive, ordered range.</exception>
    public static Scale Between(int min, int max)
        => min >= 1 && max >= min ? new(min, max) : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScaleRangeInvalid, min, max, Math.Max(1, Math.Min(min, max)), Math.Max(1, Math.Max(min, max))));

    /// <summary>
    /// Converts a positive count to a fixed scale.
    /// </summary>
    /// <param name="instances">The instance count supplied by the declaration, if any.</param>
    /// <returns>The fixed instance scale.</returns>
    /// <exception cref="ArgumentException">The instance count is less than one.</exception>
    public static implicit operator Scale(int instances)
        => instances >= 1 ? new(instances, instances) : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScaleCountInvalid, instances));

    /// <inheritdoc />
public override string ToString() => Min == Max ? Min.ToString() : $"{Min} to {Max}";
}
