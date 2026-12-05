using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// An application manifest ordered for ResourceManager application.
/// </summary>
public sealed class ResourceManagerManifest
{
    private ResourceManagerManifest(IReadOnlyList<ResourceModelEntry> applyEntries)
    {
        ApplyEntries = applyEntries;
        ApplyOrder = Array.AsReadOnly<IResource>([.. applyEntries.Select(static entry => entry.Resource)]);
    }

    /// <summary>
    /// Gets the manifest entries in dependency order.
    /// </summary>
    public IReadOnlyList<ResourceModelEntry> ApplyEntries { get; }

    /// <summary>
    /// Gets the resources in dependency order.
    /// </summary>
    public IReadOnlyList<IResource> ApplyOrder { get; }

    /// <summary>
    /// Visits each resource's prerequisites before the resource itself.
    /// </summary>
    /// <param name="manifest">The typed manifest in declaration order.</param>
    /// <returns>The resources ordered for application.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A resource is absent or duplicated, a prerequisite is absent, or the graph contains a cycle.</exception>
    public static ResourceManagerManifest Create(ResourceModel manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        return new ResourceManagerManifest(manifest.GetApplyOrder());
    }
}
