using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Exposes the bindings attached to a resource.
/// </summary>
public interface IBindableResource : IResource
{
    /// <summary>
    /// Gets the bindings of the resource.
    /// </summary>
    IReadOnlyList<IResourceBinding> Bindings { get; }

    /// <summary>
    /// Adds a binding to the resource.
    /// </summary>
    /// <param name="binding">The resource binding to add.</param>
    void Bind(IResourceBinding binding);
}
