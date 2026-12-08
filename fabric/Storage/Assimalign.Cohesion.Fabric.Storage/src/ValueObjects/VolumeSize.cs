using System;
using System.Globalization;

using Assimalign.Cohesion.Fabric.Storage.ResourceModel.Internal;

namespace Assimalign.Cohesion.Fabric.Storage.ResourceModel;

/// <summary>
/// Represents the positive capacity of a volume in bytes.
/// </summary>
public readonly record struct VolumeSize
{
    /// <summary>
    /// Creates a volume size from a positive byte count.
    /// </summary>
    /// <param name="bytes">The capacity in bytes.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is zero or negative.</exception>
    public VolumeSize(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        Bytes = bytes;
    }

    /// <summary>
    /// Gets the volume's capacity in bytes.
    /// </summary>
    public long Bytes { get; }

    /// <summary>
    /// Converts a whole-number capacity ending in Ki, Mi, Gi, or Ti into bytes.
    /// </summary>
    /// <param name="value">The capacity, such as <c>10Gi</c>.</param>
    /// <returns>The size in bytes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="value"/> is not a positive whole number with one of those suffixes, or exceeds a 64-bit byte count.
    /// </exception>
    public static implicit operator VolumeSize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bits = value.Length > 2 ? value.AsSpan(^2) switch
        {
            "Ki" => 10,
            "Mi" => 20,
            "Gi" => 30,
            "Ti" => 40,
            _ => 0,
        } : 0;

        if (bits == 0 || value[0] == '0' ||
            value.AsSpan(..^2).ContainsAnyExceptInRange('0', '9') ||
            !long.TryParse(value.AsSpan(..^2), NumberStyles.None, CultureInfo.InvariantCulture, out var capacity) ||
            capacity > (long.MaxValue >> bits))
        {
            throw new ArgumentException(StorageErrorMessages.VolumeSizeInvalid, nameof(value));
        }

        return new VolumeSize(capacity << bits);
    }
}
