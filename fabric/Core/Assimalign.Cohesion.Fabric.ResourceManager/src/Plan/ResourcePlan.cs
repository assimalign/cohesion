using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// The outcome of planning one resource.
/// </summary>
public sealed record class ResourcePlan
{
    /// <summary>
    /// Gets the resources the planned resource owns. Each child is planned, reconciled and released by the provider of its own
    /// category, before its owner.
    /// </summary>
    public IReadOnlyList<IResource> Children { get; init; } = [];
}
