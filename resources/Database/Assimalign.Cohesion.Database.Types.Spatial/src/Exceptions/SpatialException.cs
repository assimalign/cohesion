using System;

namespace Assimalign.Cohesion.Database.Types.Spatial;

/// <summary>
/// A coded failure of a spatial operation.
/// </summary>
public sealed class SpatialException : Exception
{
    internal SpatialException(SpatialErrorCode code, string message) : base(message) => Code = code;

    /// <summary>
    /// Gets the reason for refusal.
    /// </summary>
    public SpatialErrorCode Code { get; }
}
