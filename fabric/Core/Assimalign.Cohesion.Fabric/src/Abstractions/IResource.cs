using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents a typed resource and its desired state.
/// </summary>
public interface IResource
{
    /// <summary>
    /// Gets the resource identifier.
    /// </summary>
    ResourceId Id { get; }

    /// <summary>
    /// Gets the name of the resource.
    /// </summary>
    ResourceName Name { get; }

    /// <summary>
    /// Gets the category of the resource.
    /// </summary>
    ResourceCategory Category { get; }

    /// <summary>
    /// 
    /// </summary>
    IResourceProperties? Properties { get; }
}