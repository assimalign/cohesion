using System.Collections.Generic;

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
    /// Gets the resource's case-sensitive metadata.
    /// </summary>
    IDictionary<string, string> Metadata { get; }

    /// <summary>
    /// Gets the desired properties, if the resource has properties.
    /// </summary>
    IResourceProperties? Properties { get; }
}
