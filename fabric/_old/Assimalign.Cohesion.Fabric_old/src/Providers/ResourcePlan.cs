using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.ResourceModel;

/// <summary>
/// What a provider would create for a spec in an environment, before anything exists: the
/// children and the order they start in. What-if prints it.
/// </summary>
/// <param name="Children">The private children.</param>
/// <param name="Stages">The start order: each stage lists child suffixes that may start together, and a stage starts once the previous one is ready.</param>
public sealed record ResourcePlan()
{
    


    public IReadOnlyList<ResourcePlanChild> Children { get; }
    public IReadOnlyList<IReadOnlyList<ResourceName>> Stages { get; }
    /// <summary>
    /// Gets the plan of a resource that has no children.
    /// </summary>
    public static ResourcePlan Empty { get; } = new([], []);
}
