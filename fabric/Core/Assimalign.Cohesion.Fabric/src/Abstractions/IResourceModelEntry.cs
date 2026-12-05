using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public interface IResourceModelEntry
{
    /// <summary>
    ///  Gets the resource's desired state.
    /// </summary>
    IResource Resource { get; }

    /// <summary>
    /// Gets the IDs of resources in this manifest that must be applied first.
    /// </summary>
    IReadOnlyList<ResourceId> DependsOn { get; }
}
