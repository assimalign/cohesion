using System;
using System.Globalization;

namespace Assimalign.Cohesion.Fabric;

/// <summary>Converts binary sizes for provider and platform validation.</summary>
public static class ByteSizeConversions
{
    /// <summary>Gets the size in bytes.</summary>
    /// <param name="size">The binary size supplied by the declaration.</param>
    /// <returns>The number of bytes.</returns>
    /// <exception cref="OverflowException">The size is too large to represent in bytes.</exception>
    public static decimal ToBytes(ByteSize size)
        => decimal.Parse(size.Value[..^2], CultureInfo.CurrentCulture) * (1L << ("KMGT".IndexOf(size.Value[^2]) * 10 + 10));
}
