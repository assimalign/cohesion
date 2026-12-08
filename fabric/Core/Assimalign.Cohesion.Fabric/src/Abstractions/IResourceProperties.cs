using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// The desired properties of a resource.
/// </summary>
public interface IResourceProperties
{
    /// <summary>
    /// Represents the raw specification of the resource state.
    /// </summary>
    ReadOnlyMemory<byte> Spec { get; }
}
