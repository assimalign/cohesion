using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Actions;

/// <summary>
/// A resource that exposes declared actions.
/// </summary>
public interface IResourceWithActions : IResource
{
    /// <summary>
    /// Gets the actions exposed by this resource.
    /// </summary>
    IReadOnlyList<ResourceActionDefinition> Actions { get; }
}
