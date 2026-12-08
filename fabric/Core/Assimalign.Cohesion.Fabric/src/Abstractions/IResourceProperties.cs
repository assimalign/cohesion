using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// 
/// </summary>
public interface IResourceProperties
{
    /// <summary>
    /// Represents the raw specification of the resource state.
    /// </summary>
    ReadOnlyMemory<byte> Spec { get; }
}
